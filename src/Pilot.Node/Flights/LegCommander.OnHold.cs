using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The owner's hold on a flight (#771): <c>hold</c> records <see cref="FlightRow.OnHold"/>, and while it stands the node starts nothing
/// for the flight and takes no outward step (no leg, worker, planner, validator, reviewer, fixer, go-around, base merge, push, PR open
/// or merge), whoever asks: the node's own rules, the sweeps, the watchtower or a card's button. <c>unground</c> releases it and the flight takes
/// its next due step. Apart from <see cref="FlightRow.Holding"/> (the review-notes holding pattern, which holds the merge only) and
/// <see cref="LegRow.Hold"/> (a leg's wait for a package). A session already running is told and given a grace to finish the edit it
/// is on and commit it, then ended (<see cref="LegWatch.GroundGrace"/>, #962); meanwhile a worker's reports go through (finish-leg, wait-leg,
/// check and add-artifact are let through) and nothing follows them, and a reviewer's or planner's do not (review, plan-leg and planned are
/// not let through). The release starts afresh what the ground ended.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The Handled card kind that says a flight was put on the owner's hold, or released from it.</summary>
    public const string OnHoldKind = "flight-on-hold";

    /// <summary>
    /// The verbs a held flight still takes: the hold's own, and a running session's reports. A finish that pushes (the push-blocked card's
    /// <see cref="PushedWithLease"/> and <see cref="MergedWithOrigin"/>) is an outward step, so it is not taken.
    /// </summary>
    internal static bool TakenOnHold(string verb, string[]? args = null) =>
        verb is Verbs.Ground or Verbs.Unground or Verbs.WaitLeg or Verbs.Check or Verbs.AddArtifact
        || (verb == Verbs.FinishLeg && args is not [PushedWithLease or MergedWithOrigin, ..]);

    /// <summary>Who a hold names when the person gave no name of their own: a hold is the person's alone (<see cref="Standing.YourOnlyVerbs"/>).</summary>
    public const string TheOwner = "the owner";

    /// <summary>
    /// Who holds or releases, as the hold says it, on its issue too: a person's channel (<c>cli</c>, <c>gui</c>, <c>tui</c>, <c>mcp</c>), here or on another machine (<c>SE1/gui</c>), or nothing reads as
    /// <see cref="TheOwner"/>, since only the person may hold, and a name given is kept.
    /// </summary>
    public static string HeldBy(string? who) =>
        who?.Trim() is not { Length: > 0 } named || named[(named.LastIndexOf('/') + 1)..] is "cli" or "gui" or "tui" or "mcp" ? TheOwner : named;

    /// <summary>The words that refuse a step on a flight on the owner's hold; null when it is not held. The one predicate every gate asks.</summary>
    private static string? OnHoldRefusal(FlightRow flight) =>
        VerbPreconditions.OnHold(flight);

    /// <summary>Whether the flight is on the owner's hold now (by the row as it is kept, not a copy read earlier).</summary>
    public bool IsOnHold(string code) =>
        state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is { OnHold: not null };

    /// <summary>
    /// The last gate, in every start of a planner, worker or validator: one on a flight on hold now (by the row as it is kept) is
    /// refused, whoever called. The dispatch gate refuses a command; this catches the starts that come from no command of the flight's
    /// own (the leg watch's first-turn restarts, a fold into a held flight), so the hold starts nothing whichever way a start comes.
    /// </summary>
    private void RefuseIfOnHold(string code)
    {
        RefuseIfRebooting();
        if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is { } flight && OnHoldRefusal(flight) is { } onHold)
        {
            throw new FlightException(onHold);
        }
    }

    /// <summary>A reboot request that stands (#916) starts nothing: the refusal says what it is and how it ends, whoever asks, the person's own verb included.</summary>
    private void RefuseIfRebooting()
    {
        if (Gate.Reboot?.Refusal is { } held)
        {
            throw new FlightException(held);
        }
    }

    /// <summary>
    /// The node's own outward steps (a PR opened, a merge asked of GitHub, the autopilot's included) wait while a reboot request stands (#916); a merge the
    /// person presses (their own client, or their word carried by a session) still goes, as it only asks GitHub.
    /// </summary>
    private string? RebootRefusalFor(CommandRequest command) =>
        command.Verb is Verbs.Merge or Verbs.OpenPr && command.PersonsWord is null && !Sessions.ClaudeCliDelivery.IsOwner(command.Who) ? Gate.Reboot?.Refusal : null;

    /// <summary>The refusal for <paramref name="command"/> when its flight is on hold and its verb is not one a held flight takes; null otherwise.</summary>
    private string? OnHoldRefusalFor(CommandRequest command)
    {
        if (RebootRefusalFor(command) is { } rebooting)
        {
            return rebooting;
        }
        if (TakenOnHold(command.Verb, command.Args) || !command.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            return null;
        }
        var code = CodeOf(command.Target);
        return state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is { } flight ? OnHoldRefusal(flight) : null;
    }

    /// <summary>
    /// <c>ground flight/&lt;code&gt; &lt;why…&gt;</c>: records the hold, lets go of a merge the flight armed (GitHub's auto-merge disarmed, the
    /// queued PR taken out of the merge queue) and says so on a Handled card. A repeat updates the why. Under the lock.
    /// </summary>
    private async Task<string> HoldAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var why = (command.Args is { Length: > 0 } ? string.Join(' ', command.Args) : command.Why ?? "").Trim();
        var by = HeldBy(command.Who);
        if (FlightNamed(command.Target) is not { } flight)
        {
            return await LabelUnflownAsync(command.Target, hold: true, by, why, cancellationToken);
        }
        if (flight.State == FlightState.Landed)
        {
            throw new FlightException($"{flight.Code} has landed: there is nothing to hold");
        }
        if (why.Length == 0)
        {
            throw new FlightException($"ground needs why: `mcp__pilot__flight_ground {flight.Code} <why...>`");
        }
        var target = Verbs.FlightTarget(flight.Code);
        var repeat = flight.OnHold is not null;
        var since = flight.OnHold?.Since ?? time.GetUtcNow();
        var labelled = flight.OnHold?.Labelled;
        var fromLabel = flight.OnHold?.FromLabel;
        var sibling = LiveSibling(flight);
        // With a sibling of this node on the issue the hold is this flight's only: the label would hold the sibling too (#1111).
        flight = Record(flight.Code, f => f with { OnHold = new FlightOnHold { Reason = why, Since = since, By = by, Labelled = labelled, FromLabel = fromLabel, Own = sibling is not null ? true : null } }) ?? flight;

        // The label on the flight's issue, so every node sees the hold from GitHub; a failed write leaves the hold in place.
        string? labelNote = null;
        if (sibling is not null)
        {
            labelNote = $"the hold is this flight's only: {sibling.Code} flies the same {flight.Item.Noun}, so {PilotMarks.Hold} is not put on it (it would hold {sibling.Code} too)";
        }
        else if (flights.Trackers?.Of(flight.Tracker) is { } tracker)
        {
            try
            {
                using var call = CallingForHold(flight.Code, "putting its hold on its issue");
                await OffLockAsync(null, async () =>
                {
                    ForgetPrime(flight.Code);
                    await tracker.AddLabelAsync(flight.RepoPath, flight.Issue, PilotMarks.Hold, cancellationToken);
                    try
                    {
                        await tracker.CommentAsync(flight.RepoPath, flight.Issue, HoldComment(by, why), cancellationToken);
                    }
                    catch (FlightException ex)
                    {
                        labelNote = $"the label is on, but its comment was refused ({ex.Message})";
                    }
                });
                flight = Record(flight.Code, f => f.OnHold is { } h ? f with { OnHold = h with { Labelled = true } } : f) ?? flight;
            }
            catch (FlightException ex)
            {
                var github = flight.Tracker == TrackerKind.GitHub;
                flight = Record(flight.Code, f => f.OnHold is { } h ? f with { OnHold = h with { Labelled = github ? false : null } } : f) ?? flight;
                labelNote = $"{PilotMarks.Hold} could not be put on {flight.Item.Noun} ({ex.Message}): the hold stands on this node"
                    + (github ? ", and the repo sweep tries the label again" : ", and it is this node's only");
            }
        }
        else
        {
            labelNote = $"the hold is this node's only: {flight.Tracker} has no tracker here to carry {PilotMarks.Hold}";
        }

        // A merge the flight armed is let go: GitHub's auto-merge would merge it with the node down, and a queued PR would land.
        var took = new List<string>();
        string? problem = null;
        if (flight.PullRequest is not null)
        {
            using var call = CallingForHold(flight.Code, "being put on hold");
            var kept = flight;
            (took, problem) = await OffLockAsync(null, () => LabelHold.LetGoOfMergeAsync(github, kept, cancellationToken));
        }
        state.RemoveMerge(flight.Code);
        if (Record(flight.Code, f => f with { MergeWhenGreen = null }) is { } cleared)
        {
            flight = cleared;
        }
        // The cards that offer the merge or a step close: the hold refuses each button, and a release brings the due ones back.
        state.CloseCardsAbout(target, $"{flight.Code} is on hold by {by}", PrReady, MergeFailed, PrChecks.NodeMergeRefused, NextStepKind);
        state.CloseCardsAbout(target, repeat ? "the hold's reason was updated" : "on hold", OnHoldKind);
        // A held flight loads the machine no more (the held PIL895 ran the whole Pilot.Node.Tests suite for an hour after "hold all
        // flights", SE1, 2026-11-09): its running jobs end, but for its leg's check, which a cancel would count as a failure; its queued
        // ones wait (JobRunner.FlightHold) and start once it is released.
        var cancelled = flights.CancelHeldJobs?.Invoke(flight.Code, by) ?? 0;
        var detail = $"{by}: {why}. The node starts nothing for {flight.Code} and takes no outward step (no leg, worker, planner, reviewer, go-around, base merge, push, PR open or merge) until `mcp__pilot__flight_unground {flight.Code}`. "
            + LabelHold.RunningNote
            + (cancelled > 0 ? $" Its {cancelled} running {(cancelled == 1 ? "job was" : "jobs were")} cancelled (a check runs to its end); its queued ones wait for the release." : "")
            + (took.Count > 0 ? $" {string.Join(", ", took)}." : "")
            + (problem is not null ? $" {problem}." : "")
            + (labelNote is not null ? $" {labelNote}." : "");
        state.RaiseCard(CardBin.Handled, OnHoldKind, target, $"{flight.Code} is on hold by {by}: {why}", detail);
        return $"{flight.Code} is on hold{(repeat ? " (reason updated)" : "")}: {why}{(took.Count > 0 ? $"; {string.Join(", ", took)}" : "")}{(problem is not null ? $"; {problem}" : "")}{(labelNote is not null ? $"; {labelNote}" : "")}";
    }

    /// <summary>Another flight of this node, not landed, on the same repo and issue as <paramref name="flight"/>; null when it has none.</summary>
    private FlightRow? LiveSibling(FlightRow flight) =>
        state.Flights().FirstOrDefault(f => f.State != FlightState.Landed && !string.Equals(f.Code, flight.Code, StringComparison.OrdinalIgnoreCase)
            && f.Tracker == flight.Tracker && f.Issue == flight.Issue && string.Equals(f.RepoPath, flight.RepoPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>The comment on the issue that says who held the flight, from which node, and why; a sweep reads the why back from it.</summary>
    private string HoldComment(string by, string why) => $"{PilotMarks.HoldCommentStart} by {by} from {options.Machine}: {why}";

    /// <summary>The flight a <c>flight/&lt;code&gt;</c> target names on this node, or null when it flies none by that code.</summary>
    private FlightRow? FlightNamed(string target)
    {
        if (!target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            throw new FlightException($"this verb takes a flight target, {Verbs.FlightTargetPrefix}<code>, not {target}");
        }
        return state.Flights().FirstOrDefault(f => string.Equals(f.Code, CodeOf(target), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Hold or unhold of a code this node has no flight for: the repo comes from the code's prefix (against this node's flights, landed
    /// ones included) and the issue from its digits, and that issue gets or loses <see cref="PilotMarks.Hold"/>, which the node flying
    /// the flight reads on its next repo sweep.
    /// </summary>
    private async Task<string> LabelUnflownAsync(string target, bool hold, string by, string why, CancellationToken cancellationToken)
    {
        var code = CodeOf(target);
        var prefix = FlightCodes.PrefixOf(code);
        var digits = new string([.. code[prefix.Length..].TakeWhile(char.IsAsciiDigit)]);
        var known = prefix.Length == 0 ? null : state.Flights().FirstOrDefault(f => string.Equals(FlightCodes.PrefixOf(f.Code), prefix, StringComparison.OrdinalIgnoreCase));
        if (known is null || !int.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out var issue) || issue <= 0)
        {
            throw new FlightException($"There is no flight {code}, and it cannot be resolved to an issue: "
                + (known is null ? $"no flight of this node has the prefix {(prefix.Length == 0 ? "(none)" : prefix.ToUpperInvariant())}, so its repo is unknown" : $"{code} has no issue number in it"));
        }
        if (hold && why.Length == 0)
        {
            throw new FlightException($"ground needs why: `mcp__pilot__flight_ground {code} <why...>`");
        }
        if (flights.Trackers?.Of(TrackerKind.GitHub) is not { } tracker)
        {
            throw new FlightException($"this node has no GitHub tracker to label {known.Repo}#{issue}");
        }
        try
        {
            using var call = Calling(code, hold ? "putting its hold on its issue" : "taking its hold off its issue");
            await OffLockAsync(null, async () =>
            {
                ForgetPrime(code);
                if (hold)
                {
                    await tracker.AddLabelAsync(known.RepoPath, issue, PilotMarks.Hold, cancellationToken);
                    await tracker.CommentAsync(known.RepoPath, issue, HoldComment(by, why), cancellationToken);
                }
                else
                {
                    await tracker.RemoveLabelAsync(known.RepoPath, issue, PilotMarks.Hold, cancellationToken);
                    await tracker.CommentAsync(known.RepoPath, issue, $"{PilotMarks.OffHoldCommentStart}, released by {by} from {options.Machine}{(why.Length > 0 ? $": {why}" : "")}", cancellationToken);
                }
            });
        }
        catch (FlightException ex)
        {
            throw new FlightException($"{code} is not flown here, and {known.Repo}#{issue} could not be {(hold ? "labelled" : "released")}: {ex.Message}");
        }
        return $"{code} is not flown here; its issue {known.Repo}#{issue} now {(hold ? "carries" : "no longer carries")} {PilotMarks.Hold}, which the node flying it reads on its next repo sweep";
    }

    /// <summary>
    /// <c>unground flight/&lt;code&gt; [why…]</c>: releases the hold and says so on a Handled card; the caller lets the flight advance once the lock is let go.
    /// </summary>
    private async Task<string> UnholdAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var why = (command.Args is { Length: > 0 } ? string.Join(' ', command.Args) : command.Why ?? "").Trim();
        var by = HeldBy(command.Who);
        if (FlightNamed(command.Target) is not { } flight)
        {
            return await LabelUnflownAsync(command.Target, hold: false, by, why, cancellationToken);
        }
        if (flight.OnHold is null)
        {
            throw new FlightException($"{flight.Code} is not on hold: nothing to release");
        }
        var target = Verbs.FlightTarget(flight.Code);
        // With a sibling on the issue the label is not this flight's to take off: it holds the sibling too (#1111).
        var sibling = LiveSibling(flight);
        if (sibling is not null)
        {
            var own = flight.OnHold;
            if (own.Labelled == true && own.Own != true)
            {
                throw new FlightException($"{flight.Code} stays on hold: {PilotMarks.Hold} on {flight.Item.Noun} holds it, and {sibling.Code} flies the same issue; take the label off on GitHub and the repo sweep releases every flight it holds");
            }
            if (own.FromLabel == true)
            {
                Record(flight.Code, f => f.OnHold is { } h ? f with { OnHold = h with { Own = null } } : f);
                state.CloseCardsAbout(target, $"{flight.Code}'s own hold was released", OnHoldKind);
                state.RaiseCard(CardBin.Handled, OnHoldKind, target, $"{flight.Code}'s own hold is released",
                    $"released by {by}{(why.Length > 0 ? $": {why}" : "")}. {PilotMarks.Hold} on {flight.Item.Noun} still holds {flight.Code}; take the label off on GitHub to release it.");
                return $"{flight.Code}'s own hold is released; it stays on hold by {PilotMarks.Hold}, which also holds {sibling.Code}";
            }
        }
        // The label goes first: a hold released while its label stood would be put back by the next repo sweep. A label that will not
        // come off refuses the release, with why; taking it off on GitHub releases the flight on the sweep.
        if (sibling is null && flight.OnHold.Labelled == true && flights.Trackers?.Of(flight.Tracker) is { } tracker)
        {
            try
            {
                using var call = CallingForHold(flight.Code, "taking its hold off its issue");
                await OffLockAsync(null, async () =>
                {
                    ForgetPrime(flight.Code);
                    await tracker.RemoveLabelAsync(flight.RepoPath, flight.Issue, PilotMarks.Hold, cancellationToken);
                    try
                    {
                        await tracker.CommentAsync(flight.RepoPath, flight.Issue, $"{PilotMarks.OffHoldCommentStart}, released by {by} from {options.Machine}{(why.Length > 0 ? $": {why}" : "")}", cancellationToken);
                    }
                    catch (FlightException)
                    {
                        // The label is off; a comment that is refused is not worth keeping the flight held for.
                    }
                });
            }
            catch (FlightException ex)
            {
                throw new FlightException($"{flight.Code} stays on hold: {PilotMarks.Hold} could not be taken off {flight.Item.Noun} ({ex.Message}); take it off there and the repo sweep releases the flight");
            }
        }
        var offHoldAt = time.GetUtcNow();
        Record(flight.Code, f => f with { OnHold = null, OffHoldAt = offHoldAt });
        // The release lifts JobRunner.FlightHold: its queued jobs (a leg's check) look again at once.
        flights.PumpJobs?.Invoke();
        var said = $"released by {by}{(why.Length > 0 ? $": {why}" : "")}";
        state.CloseCardsAbout(target, $"{flight.Code} {said}", OnHoldKind);
        state.LiftHoldFromCards(flight.Code);
        state.RaiseCard(CardBin.Handled, OnHoldKind, target, $"{flight.Code} is off hold",
            $"{said}. It was on hold by {flight.OnHold.By} since {flight.OnHold.Since.ToLocalTime():yyyy-MM-dd HH:mm} ({flight.OnHold.Reason}). The node takes its next due step.");
        return $"{flight.Code} is off hold";
    }
}
