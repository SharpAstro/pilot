using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The holding pattern of a review that passed with notes: clearing it, the leg holding it, its end past a
/// review or a push, and the settling of a hold no leg holds.
/// </summary>
public sealed partial class LegCommander
{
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

    /// <summary>The Handled card kind that says a flight was cleared to land.</summary>
    public const string HoldingClearedKind = "holding-cleared";

    /// <summary>
    /// The watchtower's word, or the person's, that a flight in a holding pattern is cleared to land: the hold ends, the notes card
    /// closes and a Handled card says so. The node then merges it at its next look as for any passed review.
    /// </summary>
    private async Task ClearHoldingAsync(CommandRequest command, CancellationToken ct)
    {
        var flight = FlightOf(command.Target);
        if (!IsWatchtower(command.Who) && !IsPerson(flight, command.Who) && command.PersonsWord is null)
        {
            throw new FlightException("only the watchtower or the person may clear a flight in a holding pattern");
        }
        if (flight.Holding is null)
        {
            throw new FlightException($"{flight.Code} is not in a holding pattern: nothing to clear");
        }
        var why = string.Join(' ', command.Args ?? []).Trim();
        RefuseWithoutOwnersWord(flight, command, why, "clear it to land");
        ReleaseHolding(flight, command.PersonsWord is not null ? "the person" : command.Who, why);
        await RaiseReleasedMergeCardAsync(FlightOf(command.Target), ct);
    }

    /// <summary>
    /// <c>note-end</c> (#1664): the investigator, the watchtower, a leg's worker or reviewer, or the person gives one not-blocking note of the
    /// last passed round its end with evidence. The answer is written into that round (the caller in its detail), and a hold with no note left
    /// unmade is released as <see cref="SettleNodeHoldAsync"/> would; one with notes left stays.
    /// </summary>
    private async Task EndNoteAsync(CommandRequest command, CancellationToken ct)
    {
        var flight = FlightOf(command.Target);
        var args = command.Args ?? [];
        if (args.Length < 2)
        {
            throw new FlightException("note-end takes the note's id, its end (not work or addressed) and the evidence");
        }
        var id = args[0].Trim();
        var end = args[1].Trim().ToLowerInvariant();
        var evidence = string.Join(' ', args.Skip(2)).Trim();
        if (end == "not" && args.Length > 2 && args[2].Trim().ToLowerInvariant() == "work")
        {
            // An MCP call may split "not work" in two words.
            end = "not work";
            evidence = string.Join(' ', args.Skip(3)).Trim();
        }
        if (end is not ("not work" or "addressed"))
        {
            throw new FlightException($"note-end ends a note as 'not work' or 'addressed', not '{args[1]}'");
        }
        if (flight.ReviewRounds is not { Length: > 0 } rounds || rounds.OrderBy(r => r.Round).Last() is not { Verdict: ReviewState.Passed } last)
        {
            throw new FlightException($"{flight.Code} has no passed review whose notes could end: nothing to settle");
        }
        var points = ReviewPoints.Number(rounds).Where(p => p.Round == last.Round).ToList();
        if (points.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) is not { } point)
        {
            throw new FlightException($"{flight.Code}'s last passed review (round {last.Round}) has no point {id}");
        }
        if (point.Blocking)
        {
            throw new FlightException($"{point.Id} is a blocking point, not a note: only a re-review settles it");
        }
        if (evidence.Length == 0)
        {
            throw new FlightException($"note-end needs evidence: say why {point.Id} needs no change, or where it was done");
        }
        if (end == "addressed" && !ReviewPoints.HasWhere(evidence))
        {
            throw new FlightException($"{point.Id} is addressed with no where: name the file and line, a commit, a leg or a job id");
        }
        var by = command.PersonsWord is not null || command.Who is not { } who || string.IsNullOrWhiteSpace(who) ? "the person" : who;
        var answer = new ReviewPointAnswer(point.Id, end, $"{evidence} (ended by {by})");
        Record(flight.Code, f => f with { ReviewRounds = [.. rounds.Where(r => r.Round != last.Round), last with { Answers = [.. last.Answers ?? [], answer] }] });
        var after = FlightOf(command.Target);
        // A fresh review due answers the notes itself (#1410): the answer is recorded, the hold stays until that review ends it.
        if (after.Holding is not null && UnmadeNotesOf(after) is not { Count: > 0 } && !await ReviewDueAsync(after, ct))
        {
            await ReleaseNotesMadeAsync(after, $"{by} ended {point.Id} ({end}), the last note without an end", ct);
        }
    }

    /// <summary>The not-blocking notes of the flight's last passed review that have no end yet (pilot #1226).</summary>
    internal IReadOnlyList<ReviewPoints.Point> UnmadeNotesOf(FlightRow flight, string? holdLeg = null) =>
        ReviewFollowUp.UnmadeNotes(flight.ReviewRounds, NoteAnsweringReports(flight, holdLeg));

    /// <summary>
    /// The reports that may answer the last passed review's notes (#1664): every Done leg of the flight, whatever its name, that finished
    /// at or after that review's verdict (a leg that finished before it answered an earlier round), plus the done review-notes legs and the
    /// hold's leg as before. One helper, so the hold, the merge guard and the follow-up agree.
    /// </summary>
    internal IEnumerable<string?> NoteAnsweringReports(FlightRow flight, string? holdLeg = null)
    {
        var verdict = flight.Review is { State: ReviewState.Passed, FinishedAt: { } at } ? at : (DateTimeOffset?)null;
        return state.Legs(flight.Code).Where(l => l.State == LegState.Done
            && (l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) || (holdLeg is not null && l.Name == holdLeg)
                || (verdict is { } v && l.FinishedAt is { } done && done >= v))).Select(l => l.Report);
    }

    /// <summary>
    /// While the flight's notes are unmade, only the owner's word clears the hold or takes the review-notes leg out (pilot #1226): the
    /// person, or the watchtower carrying the person's word (<see cref="CommandRequest.PersonsWord"/>), with a reason. The watchtower's
    /// own judgement that the notes are not worth a round is no end.
    /// </summary>
    private void RefuseWithoutOwnersWord(FlightRow flight, CommandRequest command, string why, string what)
    {
        if (command.Who == "node" || UnmadeNotesOf(flight) is not { Count: > 0 } unmade)
        {
            return;
        }
        // The owner's word, said positively: the person, or the person's word carried by another session. A worker, a reviewer or the watchtower on its own is none.
        if (!IsPerson(flight, command.Who) && command.PersonsWord is null)
        {
            throw new FlightException($"{flight.Code}'s review notes are not done ({string.Join(", ", unmade.Select(p => p.Id))}): {(IsWatchtower(command.Who) ? "the watchtower" : $"'{command.Who}'")} may not {what}; it needs the owner's word (the person's, with a reason), or each note done, needing no change, pilot's to do, or put off with a reason");
        }
        if (why.Length == 0)
        {
            throw new FlightException($"{flight.Code}'s review notes are not done ({string.Join(", ", unmade.Select(p => p.Id))}): say why with the owner's word to {what}");
        }
    }

    /// <summary>The hold's reason while a review-notes leg flies on the flight.</summary>
    internal static string LegHoldingReason(string leg) => $"the {leg} leg is making the review's fixes";

    /// <summary>
    /// The hold's reason for <paramref name="leg"/> of <paramref name="code"/>, read from the leg (#1939): a planned leg held for an unblocker
    /// flight that has not landed waits for that flight, so the words name it; any other leg is making the review's fixes.
    /// </summary>
    internal string HoldReasonOfLeg(string code, string leg)
    {
        if (state.Legs(code).FirstOrDefault(l => l.Name == leg) is { State: LegState.Planned, Report: { } report } && report.StartsWith(HeldForUnblockerLead, StringComparison.Ordinal))
        {
            var unblocker = new string([.. report[HeldForUnblockerLead.Length..].TakeWhile(char.IsLetterOrDigit)]);
            if (unblocker.Length > 0 && state.Flights().FirstOrDefault(f => string.Equals(f.Code, unblocker, StringComparison.OrdinalIgnoreCase)) is { State: not FlightState.Landed } other)
            {
                return $"the {leg} leg waits for {other.Code} to land before it makes the review's fixes";
            }
        }
        return LegHoldingReason(leg);
    }

    /// <summary>
    /// A leg started on a flight in a holding pattern is what the hold waits on: its reason and its <c>By</c> name the leg, so the
    /// hold says what it really waits on, and its watch covers the wait (no timeout card rings while it flies).
    /// </summary>
    private void HoldForLeg(string code, string leg, string? reason = null)
    {
        if (FlightOf(Verbs.FlightTarget(code)).Holding is { } hold)
        {
            reason ??= HoldReasonOfLeg(code, leg);
            // A review-notes leg on its way answers the cards that asked for one (#1435: c32402 stayed open with the leg planned).
            if (leg.StartsWith(ReviewNotesLeg, StringComparison.Ordinal))
            {
                state.CloseCardsAbout(Verbs.FlightTarget(code), $"{leg} is planned for the notes", NotesUnmadeKind, ReviewNotesCapKind);
            }
            var held = Record(code, f => f with { Holding = hold with { Reason = reason, By = leg } });
            // A holding flight has no PR-ready card to close for the wait (#1400): a Handled line says the PR merges once the leg lands.
            if (held is { PullRequest: not null } && state.OpenLegs(code).Count > 0)
            {
                RaiseLegWaitLine(held);
            }
        }
    }

    /// <summary>
    /// A finished leg the hold waits on (whatever its name) that left the reviewed head ends the hold when its report leaves no note
    /// unmade (pilot #1338): the flight goes ready at once. True when the hold was released.
    /// </summary>
    private async Task<bool> EndHoldOfFinishedLegAsync(string code, string leg, CancellationToken cancellationToken)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: not FlightState.Landed, Holding: { By: { } by } } flight
            || by == "node" || !string.Equals(by, leg, StringComparison.Ordinal) || UnmadeNotesOf(flight, leg) is { Count: > 0 })
        {
            return false;
        }
        // The leg's report is the notes' end: it is written into the review's last round, so the merge's own guard (which reads rounds and
        // review-notes legs only) and every later look agree with the release.
        if (flight.ReviewRounds is { Length: > 0 } rounds && ReviewFollowUp.UnmadeNotes(rounds) is { Count: > 0 } open)
        {
            var last = rounds.OrderBy(r => r.Round).Last();
            var ends = open.Select(p => new ReviewPointAnswer(p.Id, "addressed", $"the {leg} leg's report")).ToArray();
            Record(code, f => f with { ReviewRounds = [.. rounds.Where(r => r.Round != last.Round), last with { Answers = [.. last.Answers ?? [], .. ends] }] });
        }
        await ReleaseNotesMadeAsync(flight, $"the {leg} leg ended with every note made", cancellationToken);
        return true;
    }

    /// <summary>The leg the hold waits on ended without moving the reviewed head: it ends the hold when its report leaves no note unmade (#1338), else the hold is the watchtower's own.</summary>
    private async Task SettleHoldOfFinishedLegAsync(string code, string leg, CancellationToken cancellationToken)
    {
        if (!await EndHoldOfFinishedLegAsync(code, leg, cancellationToken))
        {
            HoldForWatchtower(code, leg);
        }
    }

    /// <summary>The not-blocking notes as points: the last passed round's points whose text is a note given, else a note with no id.</summary>
    internal static IReadOnlyList<ReviewPoints.Point> NotePoints(FlightRow flight, IReadOnlyList<string> notes)
    {
        var known = flight.ReviewRounds is { Length: > 0 } rounds && rounds.OrderBy(r => r.Round).Last() is { Verdict: ReviewState.Passed } last
            ? ReviewPoints.Number(rounds).Where(p => p.Round == last.Round && !p.Blocking).ToList() : [];
        static string Plain(string t) => t.Trim().TrimStart('-', '*', ' ').ReplaceLineEndings(" ").Trim();
        // Each point names one note at most: exact matches are taken first, then a contained text among the points still free, so a
        // short point inside a longer note cannot give two notes one id.
        var taken = new HashSet<string>(StringComparer.Ordinal);
        ReviewPoints.Point? Take(ReviewPoints.Point? p)
        {
            if (p is not null)
            {
                taken.Add(p.Id);
            }
            return p;
        }
        var exact = notes.Select(n => Take(known.FirstOrDefault(p => !taken.Contains(p.Id) && Plain(p.Text).Length > 0 && Plain(p.Text) == Plain(n)))).ToList();
        return [.. notes.Select((n, i) => exact[i]
            ?? Take(known.FirstOrDefault(p => !taken.Contains(p.Id) && Plain(p.Text).Length > 0 && Plain(n).Contains(Plain(p.Text), StringComparison.Ordinal)))
            ?? new ReviewPoints.Point("", 0, 0, false, n))];
    }

    /// <summary>
    /// Null when a review-notes leg's finish done may go on (#1408): while the flight holds and its last round passed, the leg's report
    /// plus the done review-notes legs' must give every note of that round an end, or the hold would plan the same notes again.
    /// </summary>
    private string? NotesLegRefusal(FlightRow flight, LegRow leg, string report)
    {
        if (!leg.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) || flight.Holding is null)
        {
            return null;
        }
        var reports = state.Legs(flight.Code).Where(l => l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && l.State == LegState.Done && l.Name != leg.Name).Select(l => l.Report).Append(report);
        if (ReviewFollowUp.UnmadeNotes(flight.ReviewRounds, reports) is not { Count: > 0 } missing)
        {
            return null;
        }
        return $"{flight.Code}/{leg.Name} leaves {(missing.Count == 1 ? "a note" : "notes")} of its review without an end: {string.Join("; ", missing.Select(p => $"{p.Id}: {p.Text}"))}. "
            + "Give each a row under a `## Earlier points` heading and finish again: `| " + missing[0].Id + " | addressed | file:line |` for a note made, or `| " + missing[0].Id + " | deferred: another repo | owner/name: why |` (or `| " + missing[0].Id + " | deferred: owner decision | why |`) for one that waits.";
    }

    /// <summary>
    /// Null when a leg's finish done may go on past its `deferred: another repo` rows (pilot #1976, PDF662): each row for a point of the flight's
    /// reviews must be one the merge can route, by the same helper (<see cref="DeferredRoutes.Unroutable"/>), so a repo that does not exist is
    /// corrected by the worker now and not found at the merge. It asks on every done finish, including a leg that finished before the last
    /// passed review's verdict, whose report the merge would never read: that is intended (the issue's Done-when), a row is corrected when written.
    /// </summary>
    private string? DeferredRowsRefusal(FlightRow flight, LegRow leg, string report)
    {
        if (flight.ReviewRounds is not { Length: > 0 } || string.IsNullOrWhiteSpace(report))
        {
            return null;
        }
        var ctx = new DeferredRoutes.Context(github, flight.RepoPath, flight.Code, flight.PullRequest, flights.Repos);
        return DeferredRoutes.Unroutable(ctx, ReviewFollowUp.LegDeferred(flight.ReviewRounds, [report]), flight.RepoFollowUps) is { } why
            ? $"{flight.Code}/{leg.Name}'s report defers a point it cannot route: {why}"
            : null;
    }

    /// <summary>
    /// A flight holding for review notes that have no end gets no PR-ready card (pilot #1400): it had nothing for a person to press (the
    /// merge is refused until each note has an end) and rang the repeat detector twice a round. The release of the hold raises the one card.
    /// </summary>
    private bool HoldsForNotes(FlightRow flight) => flight.Holding is not null && UnmadeNotesOf(flight) is { Count: > 0 };

    /// <summary>The PR-ready card's words: one place for the raise at a verdict and the raise at a hold's release.</summary>
    private void RaiseMergeCard(FlightRow flight, int number, string head, string? url, string review, string reviewed)
    {
        // Always "ready to merge": a flight with unmade notes (HoldsForNotes) gets no card, so the raise only comes with every note ended.
        var legs = state.Legs(flight.Code);
        state.RaiseCard(MergeCardBin(flight.Repo), PrReady, Verbs.FlightTarget(flight.Code),
            $"{flight.Code}'s PR #{number} is ready to merge",
            $"{flight.Title ?? flight.Item.Noun}: {legs.Length} {(legs.Length == 1 ? "leg" : "legs")} done, head {CommitRefs.Short(head)}. {reviewed}: {ReviewPoints.WithoutAnswers(review)}.",
            [new CardChoice { Label = MergeLabel, Verb = Verbs.Merge, Target = Verbs.FlightTarget(flight.Code), Args = [head] }], link: url,
            summary: $"{flight.Code} is reviewed and its PR #{number} is ready. Merge lands it; dismissing leaves the PR open.",
            // The title names the PR only: a new head is a new card for a person to see, whatever was dismissed for the one before (#853).
            cause: $"ready:{number}:{head}");
    }

    /// <summary>Releases a hold whose notes all have an end: Holding null, a Handled line, and the PR-ready card says ready, not holding.</summary>
    private async Task ReleaseNotesMadeAsync(FlightRow flight, string detail, CancellationToken cancellationToken)
    {
        var code = flight.Code;
        var subject = Verbs.FlightTarget(code);
        Record(code, f => f with { Holding = null });
        state.CloseCardsAbout(subject, "the hold was released", HoldingTimeoutKind, NotesUnmadeKind, ReviewNotesCapKind);
        state.RaiseCard(CardBin.Handled, HoldingClearedKind, subject, $"{code}'s hold was released", detail);
        // A card still open from before the hold (an older release raised one) is updated in place to say ready; the notes card says the flight merges with them.
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == PrReady && c.Subject == subject) is { } ready && flight.PullRequest is { } number)
        {
            state.UpdateCard(ready.Id, $"{code}'s PR #{number} is ready to merge", ready.Detail?.Replace(HeldDetailTail, ""), ready.Choices, ready.Link, PrReady,
                $"{code} is reviewed and its PR #{number} is ready. Merge lands it; dismissing leaves the PR open.", MergeCardBin(flight.Repo));
            return;
        }
        await RaiseReleasedMergeCardAsync(FlightOf(subject), cancellationToken);
    }

    /// <summary>
    /// A flight holding for notes was given no PR-ready card (#1400): the release raises the one, at the reviewed head, from the stored row,
    /// under the guards of the restore sweep (<see cref="PrReadyWanted"/>) and after the follow-up issue is filed (as at a verdict). Nothing
    /// is raised when the restore sweep's guards say the card is not wanted (a person's dismissal of this head, a leg still open, a merge armed).
    /// </summary>
    private async Task RaiseReleasedMergeCardAsync(FlightRow released, CancellationToken cancellationToken)
    {
        if (released is not { PullRequest: not null, Review: { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } head } review } || PrReadyWanted(released, head, out _) is false)
        {
            return;
        }
        var report = released.ReviewRounds is { Length: > 0 } rounds && !string.IsNullOrWhiteSpace(rounds[^1].Findings) ? rounds[^1].Findings : review.Report ?? "passed";
        try
        {
            await RaisePrReadyAsync(released, report, review.Depth is { } depth ? ReviewPlan.Phrase(depth, review.DepthWhy) : "Reviewed", cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The hold is already released: a GitHub error must not fail the finish or the clear; the restore sweep raises the card.
            await Error.WriteLineAsync($"review: {released.Code}'s ready card after the hold's release was not raised, the next look restores it: {e.Message}");
        }
    }

    /// <summary>
    /// The guards a PR-ready card is raised under, for the restore sweep and the release of a hold alike: the flight flies with its PR open,
    /// the review passed at <paramref name="head"/>, no merge is armed, every leg is done, and no merge card of this head is open or was closed
    /// as a person's dismissal or an answered merge (one the node closed for a leg wait or a hold is not). <paramref name="waited"/> is those
    /// node-closed cards.
    /// </summary>
    private bool PrReadyWanted(FlightRow flight, string head, out List<CardRow> waited, bool githubStillOpen = false)
    {
        waited = [];
        var code = flight.Code;
        var subject = Verbs.FlightTarget(code);
        if (flight is not { State: FlightState.Flying, PullRequest: not null, Review: { State: ReviewState.Passed, ReviewedHead: { } reviewed }, MergeWhenGreen: null }
            || !string.Equals(reviewed, head, StringComparison.OrdinalIgnoreCase)
            || state.Legs(code) is not { Length: > 0 } flown || flown.Any(l => l.State != LegState.Done))
        {
            return false;
        }
        // Any merge card of this head, open or closed, is a person's dismissal or an answered merge, not undone; but not one closed for a leg wait (PIL1294).
        waited = [.. state.Cards(openOnly: false).Where(c => c.Subject == subject && c.Kind is PrReady && IsNodeWaitOutcome(c.Outcome))];
        var kept = githubStillOpen ? [.. waited, .. StaleMergeAnswers(flight.Code, head)] : waited;
        return !state.Cards(openOnly: false).Except(kept).Any(c => c.Subject == subject && c.Kind is PrReady or MergeFailed
            && (c.ClosedAt is null || c.Choices.Any(ch => ch.Verb == Verbs.Merge && ch.Args.FirstOrDefault() is { } h && string.Equals(h, head, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>How long a PR-ready card closed as an answered merge may stand for a PR GitHub still shows open, with no merge under way, before it is no answer (#1462).</summary>
    public static readonly TimeSpan MergedButOpenBound = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The PR-ready cards of <paramref name="code"/>'s <paramref name="head"/> closed as an answered merge (the node's "merged", or a
    /// person's press of the Merge choice) longer ago than <see cref="MergedButOpenBound"/>, with no merge entry open. The caller found the PR
    /// OPEN at that head and not queued, so no merge stands behind them. A dismissal, a leg wait or a node arm or queue close is not one.
    /// </summary>
    internal List<CardRow> StaleMergeAnswers(string code, string head)
    {
        var subject = Verbs.FlightTarget(code);
        if (state.Merges().FirstOrDefault(m => m.Flight == code) is { Open: true })
        {
            return [];
        }
        var now = time.GetUtcNow();
        return [.. state.Cards(openOnly: false).Where(c => c.Subject == subject && c.Kind is PrReady && c.ClosedAt is { } closed && now - closed >= MergedButOpenBound
            && (c.Outcome == "merged" || c.Outcome == MergeLabel)
            && c.Choices.Any(ch => ch.Verb == Verbs.Merge && ch.Args.FirstOrDefault() is { } h && string.Equals(h, head, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>A hold whose leg ended with nothing pushed goes back to the watchtower's own reason.</summary>
    private void HoldForWatchtower(string code, string? leg)
    {
        if (FlightOf(Verbs.FlightTarget(code)).Holding is { } hold && hold.By is { } by && by != "node" && (leg is null || string.Equals(by, leg, StringComparison.Ordinal)))
        {
            Record(code, f => f with { Holding = hold with { Reason = HoldingReason, By = "node" } });
        }
    }

    /// <summary>
    /// A push of a head past the one the review read ends a flight's hold and closes its review-notes card saying who pushed (the leg,
    /// flight pr, the PR's open): the fresh review and checks gate the merge as for any push. <paramref name="before"/> is the flight as it
    /// was before the review moved. True when the hold ended.
    /// </summary>
    private bool EndHoldPastReview(FlightRow before, string? pushedHead, string by)
    {
        // A reviewer start held by the window or by admission lets the review go (Review null, #1468): the last round's head is then what was read.
        var reviewedHead = before.Review?.ReviewedHead is { Length: > 0 } kept ? kept
            : before.ReviewRounds?.Where(r => r.Head is { Length: > 0 }).OrderByDescending(r => r.Round).FirstOrDefault()?.Head;
        if (before.Holding is null || string.IsNullOrEmpty(reviewedHead) || string.IsNullOrEmpty(pushedHead)
            || string.Equals(reviewedHead, pushedHead, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        Record(before.Code, f => f with { Holding = null });
        state.CloseCardsAbout(Verbs.FlightTarget(before.Code), $"the fixes were pushed by {by}", ReviewNotesKind, HoldingTimeoutKind, NotesUnmadeKind, ReviewNotesCapKind);
        return true;
    }

    /// <summary>
    /// Whether the flight's review reads a head the plane has left: it asked for changes, or it passed (with notes or plainly) at a head
    /// that is not the plane's now. False with no PR open.
    /// </summary>
    private async Task<bool> ReviewBehindPlaneAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        if (flight.PullRequest is null)
        {
            return false;
        }
        if (flight.Review is { State: ReviewState.Changes })
        {
            return true;
        }
        if (flight.Review is not { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } read })
        {
            return false;
        }
        var head = await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken);
        return head.Ok && head.Output.Trim() is { Length: > 0 } sha && !string.Equals(sha, read, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the fresh review of the flight's head is due (pilot #1410): a reviewer of the flight is being started, or the plane's HEAD
    /// is past the head the review read (a review-notes leg committed, and its push and review start are still on the way). While it is,
    /// the notes read as unmade only because the old head is the one looked at: the fresh review answers them, and its start ends the
    /// hold (<see cref="EndHoldPastReview"/>); <see cref="ReviewUnreadHeadAsync"/> starts it if nothing else does. So no leg is planned,
    /// no card raised and no hold released for the old head.
    /// </summary>
    private async Task<bool> ReviewDueAsync(FlightRow flight, CancellationToken cancellationToken) =>
        IsStarting(ReviewKey(flight.Code)) || await ReviewBehindPlaneAsync(flight, cancellationToken);

    private void ReleaseHolding(FlightRow flight, string? who, string why)
    {
        Record(flight.Code, f => f with { Holding = null });
        state.CloseCardsAboutBy(who ?? "node", Verbs.FlightTarget(flight.Code), $"{who} cleared it to land{(why.Length > 0 ? $": {why}" : "")}", ReviewNotesKind, HoldingTimeoutKind, NotesUnmadeKind, ReviewNotesCapKind);
        state.RaiseCard(CardBin.Handled, HoldingClearedKind, Verbs.FlightTarget(flight.Code), $"{flight.Code} is cleared to land",
            why.Length > 0 ? $"{who}: {why}" : $"cleared by {who}");
    }

    /// <summary>
    /// A hold no leg makes the fixes of never merges the flight with notes that have no end (pilot #1226): the node plans the review-notes
    /// leg when none is planned or flying (the hold then waits on it), else raises one Ring card to the owner; the hold stays. With no unmade
    /// note left (each has an end) the hold is released. False when the hold is gone or another hold than the one looked at
    /// (<paramref name="since"/>), or when it stays.
    /// </summary>
    internal async Task<bool> SettleNodeHoldAsync(string code, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var call = await EnterAsync(code, "having its hold settled", cancellationToken);
        try
        {
            var subject = Verbs.FlightTarget(code);
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: not FlightState.Landed, Holding: { } held } flight || held.Since != since)
            {
                return false;
            }
            if (await ReviewDueAsync(flight, cancellationToken))
            {
                // The fresh review answers the notes (#1410): the hold stays, nothing is planned or released.
                return false;
            }
            if (UnmadeNotesOf(flight) is { Count: > 0 } unmade)
            {
                // The flight is let go for the plan, as plan-leg refuses a flight with a call out (Dispose is safe twice).
                call.Dispose();
                await PlanOrRingForNotesCoreAsync(flight, unmade, "no review-notes leg is doing them", cancellationToken);
                return false;
            }
            await ReleaseNotesMadeAsync(flight, "every note has an end, so the node released the hold", cancellationToken);
            return true;
        }
        finally
        {
            call.Dispose();
            _one.Release();
        }
    }

    /// <summary>The Ring card kind of a flight whose review notes have no end and no review-notes leg to make them.</summary>
    public const string NotesUnmadeKind = "notes-unmade";

    /// <summary>How long a hold circles before the node asks the person about it again: the holding-timeout card's bound
    /// (<see cref="PrChecks.HoldingBound"/>) and the wait after a notes-unmade card's Keep waiting.</summary>
    public static readonly TimeSpan DefaultHoldingBound = TimeSpan.FromMinutes(30);

    /// <summary>How long a notes-unmade card closed during a hold (Keep waiting) stays closed before the node raises it again.</summary>
    public TimeSpan NotesUnmadeBound { get; set; } = DefaultHoldingBound;

    /// <summary>
    /// Under the commander's lock: plans the review-notes leg for notes with no end when none is planned or flying and the node may
    /// (unless the node does not advance); else raises one Ring card to the owner naming the notes. The hold stays either way.
    /// </summary>
    internal async Task PlanOrRingForNotesAsync(FlightRow flight, IReadOnlyList<ReviewPoints.Point> unmade, string why, CancellationToken cancellationToken)
    {
        if (await ReviewDueAsync(flight, cancellationToken))
        {
            return;
        }
        await PlanOrRingForNotesCoreAsync(flight, unmade, why, cancellationToken);
    }

    /// <summary>The plan or ring of <see cref="PlanOrRingForNotesAsync"/> once the caller has checked that no fresh review is due (one git run per look).</summary>
    private async Task PlanOrRingForNotesCoreAsync(FlightRow flight, IReadOnlyList<ReviewPoints.Point> unmade, string why, CancellationToken cancellationToken)
    {
        var subject = Verbs.FlightTarget(flight.Code);
        var onWay = state.Legs(flight.Code).Any(l => l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && l.State is LegState.Planned or LegState.Flying);
        if (onWay)
        {
            // A leg is on the way: the hold waits on it, nothing is asked of anyone.
            HoldForLeg(flight.Code, state.Legs(flight.Code).First(l => l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && l.State is LegState.Planned or LegState.Flying).Name);
            return;
        }
        // GitHub's pause holds the plan: it is not asked again before the pause end, and nothing rings (PIL1438).
        if (_stepHeldUntil.TryGetValue(flight.Code, out var pausedUntil) && time.GetUtcNow() < pausedUntil)
        {
            return;
        }
        // The owner removed the leg for these notes during this hold (#1408): no leg is planned again for them; the card below asks.
        var removed = flight.Holding?.RemovedNotes is { Length: > 0 } ids && unmade.All(p => ids.Contains(p.Id));
        var (planned, paused) = removed ? (null, false) : await PlanReviewNotesLegAsync(flight, unmade, cancellationToken);
        if (paused)
        {
            return;
        }
        if (planned is not null)
        {
            _stepHeldUntil.TryRemove(flight.Code, out _);
            HoldForLeg(flight.Code, planned);
            return;
        }
        if (!removed && ReviewNotesLegsInARow(flight) >= MaxReviewNotesLegs)
        {
            // Past the cap the cap's card is the owner's one question: raised once, and once answered (Leave it, the owner plans by hand)
            // not asked again by a notes-unmade card beside it.
            var capCards = state.CardsOf(ReviewNotesCapKind, subject);
            if (capCards.Length == 0)
            {
                RaiseReviewNotesCap(flight, [.. unmade.Select(p => p.Text)]);
                return;
            }
            if (capCards.Any(c => c.State == CardState.Open))
            {
                return;
            }
            // The cap's card was answered and no leg is on the way: a hold never stays with no open card (#1338), so the notes-unmade
            // card below is the question, bounded by NotesUnmadeBound as ever.
        }
        // One card per hold: an open one is the question. One closed during this hold (Keep waiting) is the owner's answer for a
        // while: every look settles the hold again, so without this the card came straight back; it asks again once NotesUnmadeBound
        // has passed since it was closed, as the holding-timeout card asks again a bound after its Wait.
        var now = time.GetUtcNow();
        var since = flight.Holding?.Since ?? now;
        var asked = state.CardsOf(NotesUnmadeKind, subject).Where(c => c.State == CardState.Open || c.ClosedAt >= since).ToList();
        if (asked.Any(c => c.State == CardState.Open || now - c.ClosedAt < NotesUnmadeBound))
        {
            return;
        }
        // Each ask of this hold has its own cause: the store's dismissal rule (#853) would hold a Keep waiting for a day, and here the
        // bound above is the rule.
        // In a reader's words, not pilot's (#1435): a note is "made" when the reviewer writes it, so "notes nobody has made" said the opposite.
        var title = $"{flight.Code}'s review notes are not done, and no leg is doing them";
        var one = unmade.Count == 1;
        var card = state.RaiseCard(CardBin.Ring, NotesUnmadeKind, subject, title,
            $"{(removed ? "The owner removed the review-notes leg, so the node plans none again for these notes" : why)}. Notes not done: {string.Join("; ", unmade.Select(p => $"{p.Id} {p.Text.ReplaceLineEndings(" ")}"))}. The flight does not merge with them: plan a review-notes leg by hand (plan-leg), end a note that needs no change or is done with `flight note-end {flight.Code} <id> <not work|addressed> <evidence>`, or give the owner's word with a reason (flight clear {flight.Code} <why>).",
            link: flight.PullRequestUrl,
            summary: $"The review of {flight.Code} passed with {unmade.Count} {(one ? "note" : "notes")}, and no review-notes leg is doing {(one ? "it" : "them")}. It does not merge until each note is done, needs no change, is pilot's to do, or is put off with a reason. Your word, with a reason, lets it land with the {(one ? "note" : "notes")} not done.",
            cause: $"{title} (ask {asked.Count + 1} of the hold from {since:O})");
        state.UpdateChoices(card.Id,
        [
            new CardChoice { Label = "Land it without the notes", Verb = Verbs.Clear, Target = subject, Args = ["the owner's word, given on the notes-unmade card"] },
            new CardChoice { Label = "Keep waiting", Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Args = ["waiting for the review-notes leg"] },
        ]);
    }

    /// <summary>The id the review-notes leg's example row shows: a matched note's, else the last round's first not-blocking point, else the last round's first row.</summary>
    internal static string ExampleRowId(FlightRow flight, IReadOnlyList<ReviewPoints.Point> notes)
    {
        var lastRound = flight.ReviewRounds is { Length: > 0 } rounds ? rounds.Max(r => r.Round) : 1;
        return notes.FirstOrDefault(n => n.Id.Length > 0)?.Id
            ?? (flight.ReviewRounds is { Length: > 0 } all ? ReviewPoints.Number(all).FirstOrDefault(p => p.Round == lastRound && !p.Blocking)?.Id : null)
            ?? $"R{lastRound}.1";
    }

    /// <summary>
    /// A pass with notes plans a review-notes leg by the same path as leg plan: one checklist item per note and a
    /// commit step, the check of the flight's last leg so the rerun covers the same build, with that leg's whole-suite and ci-differs reasons (read back from its done-when) so plan-leg accepts the copied check. A check that ran the whole suite is first narrowed to the flight's test classes (<see cref="CheckScope.Suggest"/> over the flight's diff) when a filter fits and the runner and filter terms accept it; otherwise the whole suite stands with its reason. The sweep starts it as any planned leg.
    /// Planned while the review is Passed and a PR is open: plan-leg has no guard against either (more work on a flight whose merge
    /// is armed takes the merge back), so nothing is bypassed. No second leg is planned while one is planned or flying.
    /// Returns the leg's name, or null when none was planned (the node does not advance, or past <see cref="MaxReviewNotesLegs"/>).
    /// </summary>
    private async Task<(string? Name, bool Paused)> PlanReviewNotesLegAsync(FlightRow flight, IReadOnlyList<ReviewPoints.Point> notes, CancellationToken cancellationToken)
    {
        // Advances is on for every real node: planning the leg is pilot's normal behaviour (#1271).
        if (!Models.Advances)
        {
            return (null, false);
        }
        var legs = state.Legs(flight.Code);
        if (legs.FirstOrDefault(l => l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && l.State is LegState.Planned or LegState.Flying) is { } onWay)
        {
            return (onWay.Name, false);
        }
        var taken = legs.Count(l => l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal));
        // The cap holds on every path that plans one, the hold's grace and release included, not only a verdict's: PIL1252 reached
        // review-notes-12 with the cap at 3, each extra leg planned by the hold after the cap had rung. Past it the owner plans by hand.
        // The cap counts legs in a row since the last pass with no notes (#1560); the name keeps the lifetime count.
        if (ReviewNotesLegsInARow(flight) >= MaxReviewNotesLegs)
        {
            return (null, false);
        }
        var name = taken == 0 ? ReviewNotesLeg : $"{ReviewNotesLeg}-{taken + 1}";
        // Each note is named by its point id (R<round>.<n>, no flight code: ReviewPoints.ParseAnswers keys a row the same way and
        // ReviewFollowUp.UnmadeNotes reads it), so the leg's report can answer it with a row.
        var clean = notes.Select(n => (n.Id, Text: n.Text.Trim().TrimStart('-', '*', ' ').ReplaceLineEndings(" "))).Where(n => n.Text.Length > 0)
            .Select(n => n.Id.Length > 0 ? $"{n.Id}: {n.Text}" : n.Text).ToList();
        // The example row's id: the first note's, else the last round's first not-blocking point, so a later round never shows R1.1.
        var rowId = ExampleRowId(flight, notes);
        var args = new List<string>
        {
            $"name={name}",
            // Make them, not defer them: "larger than the flight" turned most notes into follow-up issues nobody picked up (65 open in pilot
            // on 2026-11-21; the owner: "I want the fixer to just fix things instead of saying these 4 things need to be done later").
            "goal=make every one of the review's not-blocking notes in this flight",
            $"done-when=Each of the review's not-blocking notes is made in a commit: {string.Join("; ", clean)}. A note waits only when its change belongs in another repo or is a decision only the owner can make; size is no reason, so a test, a rename, a comment, a doc line or a refactor is made here. Answer every note in the leg's report under a ## Earlier points heading, one table row each, keyed by its id: `| {rowId} | addressed | file:line |` for a note made, or `| {rowId} | deferred: another repo | owner/name: why |` or `| {rowId} | deferred: owner decision | why |` for one that waits (it needs no commit). A report without a row for every note is refused at finish. The check passes.",
        };
        // The leg whose check and reasons are carried on: the last with a check, else the last.
        var ordered = legs.OrderBy(l => l.Order).ToList();
        var source = ordered.LastOrDefault(l => l.Check is not null) ?? ordered.LastOrDefault();
        var runsWholeSuite = false;
        if (source is { Check: { } check })
        {
            args.Add($"check={check}");
            // The check's reasons go with it: plan-leg refuses a whole-suite or off-CI check with no reason (PIL1744c5, pilot #1754).
            if (CheckScope.WholeSuite(check) is not null)
            {
                check = await NarrowedAsync(flight, check, cancellationToken) ?? check;
                args[^1] = $"check={check}";
            }
            if (CheckScope.WholeSuite(check) is not null)
            {
                runsWholeSuite = true;
                var why = CheckScope.WholeSuiteReason(source.DoneWhen)
                    ?? $"the review-notes leg reruns {source.Name}'s check, which ran the whole suite";
                args.Add($"{CheckScope.WholeSuiteKey}={why}");
            }
            if (CiShape.Mismatch(check, CiShape.Of(flight.Worktree)) is not null)
            {
                var why = CheckScope.ReasonAfter(source.DoneWhen, CiShape.DiffersMark)
                    ?? $"the review-notes leg reruns {source.Name}'s check, which differs from CI";
                args.Add($"ci-differs={why}");
            }
        }
        // The steps are the reviewer's notes, so a note naming the option would be refused by plan-leg with no reason (#2143). A
        // check that runs the whole suite has its reason above.
        if (!runsWholeSuite)
        {
            var why = CheckScope.ReasonAfter(source?.DoneWhen, CheckScope.LegRunsMark)
                ?? (clean.FirstOrDefault(CheckScope.NamesWholeSuite) is { } note
                    ? $"only if a review note asks for such a run, not where one merely mentions {Verbs.WholeSuiteArg}: {note}"
                    : null);
            if (why is not null)
            {
                args.Add($"{CheckScope.WholeSuiteKey}={why}");
            }
        }
        args.AddRange(clean.Select(n => $"item={n}"));
        args.Add("item=Commit the changes with a message that names the notes");
        try
        {
            await PlanAsync(new CommandRequest { Verb = Verbs.PlanLeg, Target = Verbs.FlightTarget(flight.Code), Who = "node", Args = [.. args] }, cancellationToken);
            return (name, false);
        }
        catch (RateLimitedException ex)
        {
            // GitHub's pause is not "no leg could be planned": it is kept on the flight's one pause clock, the sweep's, and the plan is asked again
            // once it is over (PIL1438).
            var at = time.GetUtcNow();
            _stepHeldUntil[flight.Code] = ex.ResetAt is { } reset && reset > at ? reset : at + GhBudget.UnknownReset;
            await Error.WriteLineAsync($"review: {flight.Code}'s review-notes leg waits for GitHub's pause: {ex.Message}");
            return (null, true);
        }
        catch (GitHubUnreachableException ex)
        {
            // An outage is a pause, not "no leg could be planned": the sweep asks again once GitHub answers, and nobody is told (#1934).
            await Error.WriteLineAsync($"review: {flight.Code}'s review-notes leg waits for GitHub to be reachable: {ex.Message}");
            return (null, true);
        }
        catch (FlightException ex)
        {
            await Error.WriteLineAsync($"review: {flight.Code}'s review-notes leg was not planned, the watchtower is told instead: {ex.Message}");
            return (null, false);
        }
    }

    /// <summary>The whole-suite <paramref name="check"/> filtered to the test classes of the flight's diff, or null when no filter fits (no suggestion, a failed diff, or a refusal of the narrowed check).</summary>
    private async Task<string?> NarrowedAsync(FlightRow flight, string check, CancellationToken cancellationToken)
    {
        var diff = await git.RunAsync(["diff", "--name-only", $"{flight.Base}...HEAD"], flight.Worktree, cancellationToken);
        if (!diff.Ok)
        {
            return null;
        }
        var changed = diff.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (CheckScope.Suggest(changed, flight.Worktree) is not { } suggestion)
        {
            return null;
        }
        var narrowed = CheckScope.Narrow(check, suggestion);
        return CheckScope.WholeSuite(narrowed) is null
            && TestRunner.Refusal(narrowed, flight.Worktree) is null
            && FilterTerms.Refusal(narrowed, flight.Worktree) is null
            ? narrowed : null;
    }
}
