using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// The plan-leg verb: laying a flight's legs, removing one, and refusing a flight that flies on another node.
/// </summary>
public sealed partial class LegCommander
{
    private async Task<SubTask?> PlanAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = FlightOf(command.Target);
        if (flight.State == FlightState.Landed)
        {
            throw new FlightException($"{flight.Code} has landed; a further leg is a further flight");
        }
        HoldForOverlap(flight);

        string? name = null, replaces = null, goal = null, doneWhen = null, check = null, model = null, effort = null, ciDiffers = null, wholeSuite = null, newTests = null;
        long? budget = null;
        var items = new List<CheckItem>();
        foreach (var arg in command.Args ?? [])
        {
            var equals = arg.IndexOf('=');
            if (equals <= 0)
            {
                throw new FlightException($"plan-leg takes key=value arguments (name, replaces, goal, done-when, check, ci-differs, whole-suite, new-tests, budget, model, effort, item), not '{arg}'");
            }
            var (key, value) = (arg[..equals].Trim(), arg[(equals + 1)..].Trim());
            switch (key)
            {
                case "name": name = value; break;
                case "replaces": replaces = value.Length > 0 ? value : null; break;
                case "goal": goal = value; break;
                case "done-when": doneWhen = value; break;
                case "check": check = value.Length > 0 ? value : null; break;
                case "ci-differs": ciDiffers = value.Length > 0 ? value : null; break;
                case CheckScope.WholeSuiteKey: wholeSuite = value.Length > 0 ? value : null; break;
                case FilterTerms.NewTestsKey: newTests = value.Length > 0 ? value : null; break;
                case "model": model = value.Length > 0 ? value : null; break;
                case "effort": effort = value.Length > 0 ? value : null; break;
                case "item" when value.Length > 0: items.Add(new CheckItem { Text = value }); break;
                case "budget":
                    budget = long.TryParse(value.Replace("_", "").Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var b) && b > 0
                        ? b
                        : throw new FlightException($"budget takes weighted tokens, as in budget=4000000, not '{value}'");
                    break;
                default:
                    throw new FlightException($"plan-leg knows no '{key}'");
            }
        }
        if (name is null || !LegName().IsMatch(name))
        {
            throw new FlightException("a leg needs a name of lower-case letters, digits and dashes (name=parser)");
        }
        if (name is ReviewLeg or PlanLeg)
        {
            throw new FlightException($"{name} names the flight's {(name == ReviewLeg ? "reviewer" : "planner")}, not a leg; call the leg something else");
        }
        if (string.IsNullOrWhiteSpace(goal) || string.IsNullOrWhiteSpace(doneWhen))
        {
            throw new FlightException("a leg needs a goal and a done-when (goal=… done-when=…)");
        }
        // A letter or two is a placeholder, not a brief: PIL337's leg went out with goal 'x' and done-when 'y', and its worker
        // could only fail it, with nothing to do (2026-10-27).
        if (goal.Trim().Length < 3 || doneWhen.Trim().Length < 3)
        {
            throw new FlightException($"a leg's goal and done-when say what it does and how it is known done, not '{goal.Trim()}' and '{doneWhen.Trim()}'");
        }
        var statedDoneWhen = doneWhen;
        var declaredTests = FilterTerms.ParseDeclared(newTests);
        if (declaredTests.Any(d => !ClassWord().IsMatch(d)))
        {
            throw new FlightException($"{FilterTerms.NewTestsKey} names test classes, as in --new-tests \"FooTests BarTests\", not '{newTests}'");
        }
        // The node runs a check in a shell of its own (pwsh on Windows, sh elsewhere): one wrapped in another shell has its
        // quoting read twice, and TIA1827's check, double-quoted around a $LASTEXITCODE, failed every run for it.
        if (check is not null && ShellScript.WrappingShell(check) is { } shell)
        {
            throw new FlightException(
                $"the check runs in {shell} -c/-Command of its own, but the node already runs a check in its shell (pwsh on Windows, sh elsewhere): give the command itself, without the wrapper");
        }
        if (check is not null && ShellScript.BarePipe(check) is { } pipe)
        {
            throw new FlightException(
                $"the check pipes on the | at column {pipe + 1}, outside quotes: the shell would run what follows it as a program. Quote it, as in --filter 'A|B'");
        }

        // A check runs in the plane's root (after any leading cd), so a project it names must be there: ci-differs says why a
        // build differs from CI, never that a file is somewhere it is not (PIL319).
        if (check is not null && CheckPaths.Refusal(check, flight.Worktree) is { } missing)
        {
            throw new FlightException(missing);
        }

        // A check builds as the repo's CI does (SDL144: a Debug check needing what the Release package never carries). One that
        // cannot match says why, and the reason stays with the leg, in its Done-when, where the worker and the reviewer read it.
        if (check is not null)
        {
            if (CiShape.Mismatch(check, CiShape.Of(flight.Worktree)) is { } mismatch)
            {
                if (ciDiffers is null)
                {
                    throw new FlightException(mismatch);
                }
                doneWhen = $"{doneWhen}\n{CiShape.DiffersMark}{ciDiffers}";
            }
        }

        // A check's test switches belong to the runner its folder selects: --project and --filter-class fail on VSTest, --filter on
        // Microsoft.Testing.Platform, at the recheck otherwise (pilot #1132).
        if (check is not null && TestRunner.Refusal(check, flight.Worktree) is { } runner)
        {
            throw new FlightException(runner);
        }

        // A filter term that matches no test runs nothing and still exits 0 (pilot #1157): a class the leg adds is declared with new-tests.
        if (check is not null)
        {
            var unmatched = FilterTerms.Refusal(check, flight.Worktree, declaredTests)
                ?? FilterTerms.DoneWhenRefusal(statedDoneWhen, check, flight.Worktree, declaredTests);
            if (unmatched is not null)
            {
                throw new FlightException(unmatched);
            }
        }
        if (declaredTests.Count > 0)
        {
            doneWhen = $"{doneWhen}\n{FilterTerms.NewTestsMark}{string.Join(", ", declaredTests)}";
        }

        // A check fits its change: a dotnet test with no filter runs the whole suite, which is CI's on the PR. The refusal suggests
        // the filter from what the flight has changed so far.
        if (check is not null && CheckScope.WholeSuite(check) is { } whole)
        {
            if (wholeSuite is null)
            {
                string? suggestion = null;
                var diff = await git.RunAsync(["diff", "--name-only", $"{flight.Base}...HEAD"], flight.Worktree, cancellationToken);
                if (diff.Ok)
                {
                    suggestion = CheckScope.Suggest(diff.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), flight.Worktree);
                }
                throw new FlightException(CheckScope.Refusal(whole, suggestion));
            }
            doneWhen = $"{doneWhen}\n{CheckScope.WholeSuiteMark}{wholeSuite}";
        }
        // A step may ask for a whole suite beside a filtered check (or none): the reason is kept, or the node refuses the run the
        // step asks for and the leg fails with its work done (#2143).
        else if (wholeSuite is not null)
        {
            doneWhen = $"{doneWhen}\n{CheckScope.LegRunsMark}{wholeSuite}";
        }
        else if (items.FirstOrDefault(i => CheckScope.NamesWholeSuite(i.Text)) is { } step)
        {
            throw new FlightException(CheckScope.StepRefusal(step.Text));
        }

        // The repo's invariant tests ride along any filtered dotnet test, so the stored check is the one that runs everywhere.
        if (check is not null)
        {
            check = InvariantChecks.With(check);
        }

        var legs = state.Legs(flight.Code);
        var known = legs.FirstOrDefault(l => l.Name == name);
        if (known is not null && known.State != LegState.Planned)
        {
            throw new FlightException($"{flight.Code}/{name} is {known.State.ToString().ToLowerInvariant()}; only a planned leg is planned again");
        }
        // More work on a flight whose merge is armed or queued: the merge is taken back first, and a refusal refuses the leg.
        await TakeMergeBackAsync(flight, Verbs.PlanLeg, $"a new leg, {name}, was planned", cancellationToken);
        // The lock was let go for GitHub: the legs are read again, as they are now.
        legs = state.Legs(flight.Code);
        known = legs.FirstOrDefault(l => l.Name == name);
        if (known is not null && known.State != LegState.Planned)
        {
            throw new FlightException($"{flight.Code}/{name} is {known.State.ToString().ToLowerInvariant()}; only a planned leg is planned again");
        }
        // Replaces: checked on the legs as they are now, the lock having been let go above (pilot #1839).
        LegRow? old = null;
        if (replaces is not null && replaces != name)
        {
            old = legs.FirstOrDefault(l => l.Name == replaces)
                ?? throw new FlightException($"{flight.Code} has no leg {replaces} to replace");
            if (old.State != LegState.Planned)
            {
                throw new FlightException($"{flight.Code}/{replaces} is {old.State.ToString().ToLowerInvariant()}; only a planned leg is replaced");
            }
            if (known is not null)
            {
                throw new FlightException($"{flight.Code}/{name} is another leg already; plan it again under its own name, or give the replacement a new one");
            }
        }
        // Planned again, the leg is validated afresh: its row is replaced, and a no-go that rang about it is moot.
        if (known is not null)
        {
            state.CloseCardsAbout(Verbs.LegTarget(flight.Code, name), $"{flight.Code}/{name} was planned again", NoGoKind, ValidatingKind);
        }
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), $"{name} was planned: {flight.Code} flies on", ReadyToLayKind);
        state.PutLeg(new LegRow
        {
            Flight = flight.Code,
            Name = name,
            Order = known?.Order ?? old?.Order ?? (legs.Length == 0 ? 1 : legs.Max(l => l.Order) + 1),
            Goal = goal,
            Checklist = [.. items],
            DoneWhen = doneWhen,
            Check = check,
            State = LegState.Planned,
            Budget = budget,
            Model = model,
            Effort = effort,
            // Planned again, the leg keeps the sub-task it has: it is the same leg in the work item.
            SubTask = known?.SubTask,
        });
        if (old is not null)
        {
            // No await from the put to here: the flight never has a moment with no leg left to fly.
            state.RemoveLeg(flight.Code, old.Name);
            HoldForWatchtower(flight.Code, old.Name);
            CloseCardsOfLeg(flight, old.Name, $"{flight.Code}/{old.Name} was replaced by {name}");
            state.RaiseCard(CardBin.Handled, LegReplacedKind, Verbs.FlightTarget(flight.Code),
                $"{flight.Code}/{old.Name} replaced by {name} by {command.Who}", $"{command.Who} replaced the planned leg {old.Name} with {name}, which flies at its order.");
            return old.SubTask;
        }
        if (known is null)
        {
            RaiseLegCapCard(flight, name, legs.Length + 1, command.Who);
        }
        return null;
    }

    /// <summary>The card a replaced leg leaves, a line naming the old leg, the new one and who.</summary>
    public const string LegReplacedKind = "leg-replaced";

    // What was offered or said about a leg taken out is moot, and so is a plan card and a leg-cap card that offered its start or its remove.
    private void CloseCardsOfLeg(FlightRow flight, string leg, string why)
    {
        state.CloseCardsAbout(Verbs.LegTarget(flight.Code, leg), why);
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), why, PlannedKind);
        // PIL1493: the leg-cap card that offered to remove this leg does not outlive it. Only that card closes; another leg's stays.
        var removeTarget = Verbs.LegTarget(flight.Code, leg);
        foreach (var cap in state.Cards(openOnly: true).Where(c => c.Kind == LegCapKind && c.Subject == Verbs.FlightTarget(flight.Code)
            && c.Choices.Any(ch => ch.Verb == Verbs.RemoveLeg && ch.Target == removeTarget)).ToList())
        {
            state.CloseCard(cap.Id, $"{SupersededOutcome}{why}", "node");
        }
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.+]*$")]
    private static partial Regex ClassWord();

    /// <summary>The card a flight's second extra leg raises: it grew past the legs its planner laid.</summary>
    public const string LegCapKind = "leg-cap";

    /// <summary>
    /// PIL1493: the start of the outcome of a leg-cap card closed because what it asked about was removed or replaced (its leg taken
    /// out, a further leg's card raised). <see cref="RepeatDetector"/> reads it back from the stored outcome, so a card closed so and
    /// the card for what replaced it are one decision, not a repeat. The outcome is a plain string, so no stored member is added.
    /// </summary>
    public const string SupersededOutcome = "superseded: ";

    /// <summary>How many legs past the plan a flight may add without a card to the owner (PIL795).</summary>
    public const int ExtraLegsFree = 1;

    /// <summary>
    /// PIL795: a flight's legs grow by at most <see cref="ExtraLegsFree"/> past what was laid when it was planned without a card to the
    /// owner. The leg is planned all the same; the card says so and offers to take it out. A flight with no recorded plan has no cap;
    /// that includes one a fold cleared, from the fold until its plan is said (pilot #1453).
    /// </summary>
    private void RaiseLegCapCard(FlightRow flight, string leg, int count, string? who)
    {
        var fresh = state.Flights().FirstOrDefault(f => f.Code == flight.Code);
        if (fresh?.PlannedLegs is not { } planned)
        {
            return;
        }
        // PIL1493: a leg the person (or their own controller session) plans is part of the plan, not the flight's own growth, so the
        // plan's count takes it: the next leg a worker plans is counted against the legs the flight itself added, and the person's
        // leg uses none of its free extra. A person's leg removed later leaves the count one higher; that errs towards no card.
        var byPerson = PlannedByPerson(flight, who);
        if (byPerson)
        {
            Record(flight.Code, f => f with { PlannedLegs = (f.PlannedLegs ?? planned) + 1 });
        }
        if (count <= planned + ExtraLegsFree)
        {
            return;
        }
        var subject = Verbs.FlightTarget(flight.Code);
        // PIL1294: a review-notes leg within its own cap (legs in a row since the last pass with no notes, #1560) is expected (#1271, #1275),
        // so it is a Handled line, never a card for the owner.
        if (leg.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && ReviewNotesLegsInARow(flight) <= MaxReviewNotesLegs)
        {
            state.RaiseCard(CardBin.Handled, LegCapKind, subject, $"{flight.Code}: {leg} is within the review-notes cap",
                $"{leg} makes the review's notes, one of at most {MaxReviewNotesLegs} review-notes legs a flight is given, so it is not an extra leg to ask about.");
            return;
        }
        // PIL1539: past the cap, a review-notes leg is what the flight's review-notes-cap or notes-unmade card asks the owner (or an
        // investigator) to plan by hand, so it is that card's answer, not growth to ask about. The node itself plans none past the cap.
        // A card still open counts, and so does one closed during the flight's current hold (answered 'Leave it for now' or closed by
        // this very plan). Whoever planned it; the card is read fresh from the state.
        if (leg.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && CardAskingForByHandNotesLeg(fresh, subject) is { } asked)
        {
            state.RaiseCard(CardBin.Handled, LegCapKind, subject, $"{flight.Code}: {leg} answers the {asked.Kind} card {asked.Id}",
                $"{leg} was planned by hand as the {asked.Kind} card {asked.Id} asks; the node itself plans no review-notes leg past the cap of {MaxReviewNotesLegs}, so it is not an extra leg to ask about.");
            return;
        }
        // The open card asked about the count before this leg; the line or card raised next is about the count now (PIL1493: closed as
        // superseded, so the two are one decision to RepeatDetector).
        state.CloseCardsAbout(subject, SupersededOutcome + "a further leg was planned", LegCapKind);
        // PIL1493: a leg the person (or their own controller session) plans past the plan is their decision already, so no question is owed.
        if (byPerson)
        {
            state.RaiseCard(CardBin.Handled, LegCapKind, subject, $"{flight.Code}: {who} planned {leg} past the plan",
                $"{who} planned {leg}, which makes {count} legs where the plan said {planned}. The person has decided, so no question is owed.");
            return;
        }
        state.RaiseCard(CardBin.ForYou, LegCapKind, subject,
            $"{flight.Code}: {count} legs, {planned} planned ({count - planned} extra)",
            $"The plan said {planned} {(planned == 1 ? "leg" : "legs")} and {leg} makes it {count}: more than {ExtraLegsFree} extra. {leg} is planned and flies in its turn; Remove it takes it out, or leave it if the issue needs it.",
            [new CardChoice { Label = $"Remove {leg}", Verb = Verbs.RemoveLeg, Target = Verbs.LegTarget(flight.Code, leg) }]);
    }

    /// <summary>
    /// PIL1539: the newest review-notes-cap or notes-unmade card on the subject that asks for a review-notes leg by hand: one still open,
    /// or one closed during the flight's current hold. Null when there is none.
    /// </summary>
    private CardRow? CardAskingForByHandNotesLeg(FlightRow flight, string subject) =>
        new[] { ReviewNotesCapKind, NotesUnmadeKind }
            .SelectMany(kind => state.CardsOf(kind, subject))
            .Where(c => c.State == CardState.Open || (flight.Holding is { } hold && c.ClosedAt >= hold.Since))
            .OrderByDescending(c => c.At)
            .FirstOrDefault();

    /// <summary>
    /// PIL1493: whether the sender of a plan-leg is the person: a client (the CLI, the GUI) or a session the node did not start, such as
    /// the person's own controller session. Not the person, named in this one place: whoever <see cref="IsPerson"/> refuses (the node,
    /// the watchtower, the leg watch, the flight's reviewer and workers); any session named for this flight
    /// (<see cref="FlightSessionPrefix"/>: its planner, workers, validators, tickers and reviewer, and any kind added later under that
    /// name); and any name the node's own naming gives a role (<see cref="SessionRoles.Resolve"/>: workers and planners of any flight,
    /// reviewers, fixers, designers, investigators, watchtowers). The name is read, not the session's row: the tracker lists a session
    /// only on its next poll, and it makes an ad hoc session opened in a flight's plane that flight's worker
    /// (<see cref="SessionTracker"/>'s JoinFlight), so the person's own controller session there has a worker's row.
    /// </summary>
    private bool PlannedByPerson(FlightRow flight, string? who) =>
        who is not null && IsPerson(flight, who)
        && !who.StartsWith(FlightSessionPrefix(flight), StringComparison.OrdinalIgnoreCase)
        && SessionRoles.Resolve(who).Role == SessionRole.AdHoc;

    /// <summary>The card a removed leg leaves, a line saying it went and why.</summary>
    public const string LegRemovedKind = "leg-removed";

    // Returns the removed leg's sub-task, for the work item to close it.
    private SubTask? Remove(CommandRequest command)
    {
        var (flight, leg) = LegOf(command.Target);
        if (flight.State == FlightState.Landed)
        {
            throw new FlightException($"{flight.Code} has landed; its legs stay as they flew");
        }
        if (leg.State != LegState.Planned)
        {
            throw new FlightException($"{flight.Code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()}; only a planned leg is taken out");
        }

        var why = string.Join(' ', command.Args ?? []).Trim();
        // A review-notes leg is what makes the notes: while they are unmade only the owner's word takes it out (pilot #1226).
        if (leg.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && flight.Holding is not null)
        {
            RefuseWithoutOwnersWord(flight, command, why, $"remove the {leg.Name} leg");
        }
        // The owner's remove holds until there is a new reason (#1408): the notes unmade now are not planned again in this hold.
        if (leg.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && flight.Holding is not null && command.Who != "node"
            && UnmadeNotesOf(flight) is { Count: > 0 } removedNotes)
        {
            Record(flight.Code, f => f.Holding is { } h ? f with { Holding = h with { RemovedNotes = [.. (h.RemovedNotes ?? []).Union(removedNotes.Select(p => p.Id))] } } : f);
        }
        state.RemoveLeg(flight.Code, leg.Name);
        if (leg.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal))
        {
            EndFixDue(flight.Code);
        }
        // A hold that named the leg waits on it no more: it is the watchtower's again (or the node's, with none running).
        HoldForWatchtower(flight.Code, leg.Name);
        // The legs after it close up the order, so a plan's numbered list and the next order Plan takes stay contiguous.
        var order = 0;
        foreach (var kept in state.Legs(flight.Code))
        {
            order++;
            if (kept.Order != order)
            {
                state.PutLeg(kept with { Order = order });
            }
        }
        CloseCardsOfLeg(flight, leg.Name, $"{flight.Code}/{leg.Name} was removed");
        state.RaiseCard(CardBin.Handled, LegRemovedKind, Verbs.FlightTarget(flight.Code),
            $"{flight.Code}/{leg.Name} removed by {command.Who}", why.Length > 0 ? why : null);
        RaiseReadyToLay(flight, leg.Name, command.Who);
        return leg.SubTask;
    }

    /// <summary>The For-you card a flight raises when someone but the node took out its last planned leg and every leg left is done (pilot #1839): it is ready to lay, and waits for Open the PR.</summary>
    public const string ReadyToLayKind = "ready-to-lay";

    private void RaiseReadyToLay(FlightRow flight, string removed, string? who)
    {
        if (who == "node" || state.Flights().FirstOrDefault(f => f.Code == flight.Code) is not { PullRequest: null })
        {
            return;
        }
        var left = state.Legs(flight.Code);
        if (left.Length == 0 || left.Any(l => l.State != LegState.Done) || ReadyToLayOpen(flight.Code))
        {
            return;
        }
        state.RaiseCard(CardBin.ForYou, ReadyToLayKind, Verbs.FlightTarget(flight.Code),
            $"{flight.Code} is ready to lay: {removed} was removed by {who}",
            $"{who} removed {removed}, the last planned leg, and every leg left is done. The node does not lay the flight by itself while a leg may be planned next. Plan one and the flight flies on, or lay it now. Dismissing this card lays it.",
            [new CardChoice { Label = "Open the PR", Verb = Verbs.OpenPr, Target = Verbs.FlightTarget(flight.Code) }]);
    }

    /// <summary>Whether a ready-to-lay card is open on the flight, read from the stored cards so a restarted node keeps the hold.</summary>
    private bool ReadyToLayOpen(string code)
        => state.Cards(openOnly: true).Any(c => c.Kind == ReadyToLayKind && c.Subject == Verbs.FlightTarget(code));

    /// <summary>The ring a planner or a leg refused for a flight a peer node flies raises, naming the peer.</summary>
    public const string FlownElsewhereKind = "flown-elsewhere";

    /// <summary>
    /// Why a plan-flight or start-leg is refused: a reachable peer node flies the flight's branch, and a flight is flown by one
    /// node, so two nodes never fly one branch. Rings it on the flight. Null when none does (or the verb is another, or the flight unknown).
    /// </summary>
    private async Task<string?> PeerRefusalAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        if (command.Verb is not (Verbs.PlanFlight or Verbs.StartLeg) || state.Flights().FirstOrDefault(f => string.Equals(f.Code, CodeOf(command.Target), StringComparison.OrdinalIgnoreCase)) is not { State: not FlightState.Landed } flight)
        {
            return null;
        }
        if (await flights.FlownByPeerAsync(flight.RepoPath, null, flight.Branch, cancellationToken) is not { } peer)
        {
            return null;
        }
        var why = $"{peer.Code} flies {flight.Branch} on {peer.Node}: {flight.Code} is flown by one node, so it is not {(command.Verb == Verbs.PlanFlight ? "planned" : "started")} here";
        state.RaiseCard(CardBin.Handled, FlownElsewhereKind, Verbs.FlightTarget(flight.Code), $"{flight.Code} is flown on {peer.Node} too", why);
        return why;
    }

    private static string CodeOf(string target) =>
        target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) ? target[Verbs.FlightTargetPrefix.Length..].Split('/')[0] : "";
}
