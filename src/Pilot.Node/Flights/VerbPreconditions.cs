using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Why the node would refuse a flight verb now (pilot #1325): <see cref="Why"/> is the words the command throws and the card's choice
/// shows, and <see cref="ClearsByItself"/> says the cause goes without anyone's press (legs not done: the review or merge comes once
/// they land; another leg flying), so a card whose every choice is refused for such a reason need not wait on a person.
/// <see cref="Class"/> is the merge refusal's class for the merge verbs.
/// </summary>
public sealed record VerbRefusal(string Why, bool ClearsByItself = false, MergeRefusal? Class = null);

/// <summary>
/// One precondition predicate per flight verb a card offers, over the state the node holds (the flight, its legs, the open cards) and
/// nothing else: no git, no GitHub, no clock, no who. The command calls it first and throws <see cref="FlightException"/> with its
/// words; <see cref="ChoiceAvailability.WhyNot"/> calls it to mark a card's choice, so a choice shown available is never refused by its
/// command's own precondition. A refusal that depends on who presses (the watchtower's caps, a review loop held for anyone but the
/// person) stays in the command: a card press is judged as the person's.
/// </summary>
public static class VerbPreconditions
{
    /// <summary>The verbs <see cref="For"/> has a predicate for (pilot #1325): a card offering one is marked from it and its command refuses with its words.</summary>
    public static readonly IReadOnlySet<string> Covered = new HashSet<string>
    {
        Verbs.StartReview, Verbs.GoAround, Verbs.StartLeg, Verbs.HoldForFollowUp, Verbs.Merge, Verbs.RerunChecks, Verbs.OpenPr, Verbs.EnsureFollowUps,
    };

    /// <summary>
    /// The flight and leg verbs a card offers that have no state precondition the node can mark, each with why, so a guard can tell
    /// "none" from "forgotten". A verb that gains a precondition moves to <see cref="Covered"/>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> NoPrecondition = new Dictionary<string, string>
    {
        [Verbs.Land] = "the card is closed when its cause goes; the command's checks read the plane and GitHub, and its one state-only refusal (a planned leg never started) is not marked here",
        [Verbs.FlyAnyway] = "the card is closed when the package wait goes; the command refuses a landed flight or one waiting for no package, which the late-package card's own life already tracks",
        [Verbs.Disconnect] = "it ends a connection between flights, whatever state either is in",
        [Verbs.ExtendBudget] = "it raises a leg's budget, which any leg may have",
        [Verbs.RemoveLeg] = "the command's checks read the leg's own rows as it removes it, with nothing to mark beforehand",
        [Verbs.AnswerAsk] = "a held ask's card: the ask is the state it is offered in, and the card closes when it ends",
        [Verbs.PlanFlight] = "it asks for a plan, which a flight with no legs or a refused plan is offered",
        [Verbs.FinishLeg] = "the command judges the leg's worker and plane as it runs",
        [Verbs.Fold] = "an overlap answer: the overlap card is the state it is offered in",
        [Verbs.ConnectOverlap] = "an overlap answer: the overlap card is the state it is offered in",
        [Verbs.Separate] = "an overlap answer: the overlap card is the state it is offered in",
        [Verbs.FixPr] = "a PR verb: what refuses it is the PR's review state, read from GitHub",
        [Verbs.EndFix] = "a PR verb: what refuses it is who sent it and the PR's review row, read as it runs",
        [Verbs.ClaimPr] = "a PR verb: what refuses it is who sent it, the PR's review row and its head on GitHub, read as it runs",
        [Verbs.UnclaimPr] = "a PR verb: what refuses it is the claim on the PR's review row, read as it runs",
        [Verbs.PushFix] = "a PR verb: what refuses it is the PR's state on GitHub and the kept fix worktree on disk, read as it runs",
        [Verbs.KeepFixPatch] = "a PR verb: what refuses it is a live fixer and the fix worktree on disk, read as it runs",
        [Verbs.Review] = "a PR verb: what refuses it is the PR's review state, read from GitHub",
        [Verbs.ClosePr] = "a PR verb: what refuses it is GitHub's answer for the PR and its issues",
        [Verbs.KeepPr] = "a PR verb: it only records the person's choice on the review",
        [Verbs.AllowRound] = "a PR verb: the round cap it lifts is read from the review's rounds",
        [Verbs.NoteEnd] = "it ends a review note with evidence, which any flight with a passed review may have",
        [Verbs.Clear] = "it clears a flight's review notes, which any flight may do",
        [Verbs.FlightPriority] = "a priority may be set on a flight in any state",
        [Verbs.FlightOrder] = "a flight may be ordered in any state but landed (the verb says so itself)",
        [Verbs.WithdrawFlight] = "the nothing-to-plan card is closed when its flight goes or is planned again; the command refuses a landed flight or one with a PR, which the card's own life already tracks",
        [Verbs.MoveFlight] = "the command judges the peer and the push as it runs",
    };

    /// <summary>The words that refuse a step on a flight on the owner's hold; null when it is not held. The one predicate every gate asks.</summary>
    public static string? OnHold(FlightRow flight) =>
        flight.OnHold is { } hold
            ? $"{flight.Code} is on hold by {hold.By}: {hold.Reason}; mcp__pilot__flight_unground {flight.Code} releases it"
            : null;

    /// <summary>The words for a flight that is not flying: a held one names what it waits for.</summary>
    private static string NotFlying(FlightRow flight) =>
        flight.State == FlightState.Held ? ChoiceAvailability.HeldReason(flight) : $"{flight.Code} is {flight.State.ToString().ToLowerInvariant()}";

    private static string Lower(LegState state) => state.ToString().ToLowerInvariant();

    private static List<string> LegsNotDone(IEnumerable<LegRow> legs) =>
        [.. legs.Where(l => l.State != LegState.Done).OrderBy(l => l.Order).Select(l => l.Name)];

    /// <summary>Making the follow-ups' flights: a recorded follow-up still has none, and the flight has landed or the follow-up was recorded with --package (its flight is made now).</summary>
    public static VerbRefusal? EnsureFollowUps(FlightRow flight) =>
        flight.RepoFollowUps.All(f => f.Flight is not null || f.NoFlight is not null) ? new VerbRefusal($"every follow-up of {flight.Code} has a flight{(flight.RepoFollowUps.Any(f => f.Flight is null) ? " or is a plain issue no flight will make" : "")}")
        : flight.State != FlightState.Landed && !flight.RepoFollowUps.Any(f => f is { Flight: null, NoFlight: null, Package: true })
            ? new VerbRefusal($"{flight.Code} has not landed: a follow-up recorded without --package gets its flight when it does")
        : null;

    /// <summary>The follow-ups a flight recorded with <c>--package</c>: the other repo's release is what the flight needs before it can land. Not one no flight will make (pilot #2089), which nothing waits for.</summary>
    public static IEnumerable<CrossRepoFollowUp> PackageFollowUps(FlightRow flight) => flight.RepoFollowUps.Where(f => f is { Package: true, NoFlight: null });

    /// <summary>Holding a failed leg for its flight's <c>--package</c> follow-up: the leg failed, the flight not landed, and such a follow-up recorded. Whether its flight has landed is the command's to read.</summary>
    public static VerbRefusal? HoldForFollowUp(FlightRow flight, LegRow leg)
    {
        if (flight.State == FlightState.Landed)
        {
            return new VerbRefusal($"{flight.Code} has landed");
        }
        if (leg.State != LegState.Failed)
        {
            return new VerbRefusal($"{flight.Code}/{leg.Name} is {Lower(leg.State)}; a hold for a follow-up is for a leg that failed");
        }
        return PackageFollowUps(flight).Any() ? null : new VerbRefusal($"{flight.Code} has no follow-up recorded with --package to wait for");
    }

    /// <summary>A review's start: the flight not landed and every leg done. The legs wait clears by itself, as the review starts once they land.</summary>
    public static VerbRefusal? StartReview(FlightRow flight, IEnumerable<LegRow> legs)
    {
        if (flight.State == FlightState.Landed)
        {
            return new VerbRefusal($"{flight.Code} has landed");
        }
        return LegsNotDone(legs) is { Count: > 0 } open
            ? new VerbRefusal($"{flight.Code} has legs not done: {string.Join(", ", open)}; its review starts by itself once they land", ClearsByItself: true)
            : null;
    }

    /// <summary>
    /// A leg's go-around: the owner's hold, then a leg flying or failed (a done leg only for <paramref name="doneLegGoesRound"/>, the
    /// command's own reasons it knows, the review asking for changes, or an open PR-ready or merge-failed card of the flight offering
    /// a go-around), then the flight flying or held.
    /// </summary>
    public static VerbRefusal? GoAround(FlightRow flight, LegRow leg, IEnumerable<CardRow> openCards, bool doneLegGoesRound = false)
    {
        if (OnHold(flight) is { } onHold)
        {
            return new VerbRefusal(onHold);
        }
        var offered = leg.State == LegState.Done
            && (doneLegGoesRound
                || flight.Review is { State: ReviewState.Changes }
                || openCards.Any(c => c.State == CardState.Open && c.Kind is LegCommander.MergeFailed or LegCommander.PrReady
                    && c.Subject == Verbs.FlightTarget(flight.Code) && c.Choices.Any(ch => ch.Verb == Verbs.GoAround)));
        if (leg.State is not (LegState.Flying or LegState.Failed) && !offered)
        {
            return new VerbRefusal($"{flight.Code}/{leg.Name} is {Lower(leg.State)}; a go-around is for a leg flying or failed, or done when the review asked for changes");
        }
        // A held flight takes it as a waiting round (#1993).
        return flight.State is not (FlightState.Flying or FlightState.Held) ? new VerbRefusal(NotFlying(flight)) : null;
    }

    /// <summary>A leg's start: the flight flying, the leg planned, no other leg flying, no earlier leg not done. Another leg flying clears by itself.</summary>
    public static VerbRefusal? StartLeg(FlightRow flight, LegRow leg, IReadOnlyCollection<LegRow> legs)
    {
        if (flight.State != FlightState.Flying)
        {
            return new VerbRefusal(NotFlying(flight));
        }
        if (leg.State != LegState.Planned)
        {
            return new VerbRefusal($"{flight.Code}/{leg.Name} is {Lower(leg.State)}; a go-around starts it again");
        }
        if (legs.FirstOrDefault(l => l.State == LegState.Flying) is { } flying)
        {
            return new VerbRefusal($"{flight.Code}/{flying.Name} is flying: one leg at a time on a plane", ClearsByItself: true);
        }
        return legs.OrderBy(l => l.Order).FirstOrDefault(l => l.Order < leg.Order && l.State != LegState.Done) is { } before
            ? new VerbRefusal($"{flight.Code}/{before.Name} comes first and is {Lower(before.State)}")
            : null;
    }

    /// <summary>
    /// A merge, or a re-run of its checks, before GitHub is asked: the flight flying, every leg done, its review passed, and no open
    /// design question on its PR. The holding pattern (the person's word releases it) stays in the command.
    /// </summary>
    public static VerbRefusal? Merge(FlightRow flight, IEnumerable<LegRow> legs, IEnumerable<CardRow> openCards)
    {
        if (flight.State != FlightState.Flying)
        {
            return new VerbRefusal(NotFlying(flight), Class: MergeRefusals.Unclassified);
        }
        if (LegsNotDone(legs) is { Count: > 0 } open)
        {
            return new VerbRefusal($"{flight.Code} has legs not done: {string.Join(", ", open)}", ClearsByItself: true, MergeRefusals.NodeWait);
        }
        if (flight.Review is not { State: ReviewState.Passed })
        {
            return new VerbRefusal(flight.Review is null
                ? $"{flight.Code} has not been reviewed; open its PR with the node (flight pr), which starts the review"
                : flight.Review.State == ReviewState.Changes ? $"{flight.Code}'s review asks for changes"
                : $"{flight.Code}'s review is still in progress", Class: MergeRefusals.NodeWait);
        }
        if (PrRef.Parse(flight.PullRequestUrl) is { } own
            && openCards.FirstOrDefault(c => c.State == CardState.Open && c.Kind == PrReviews.DesignKind && c.Subject == Verbs.PrTarget(own.Repo, own.Number)) is { } design)
        {
            return new VerbRefusal($"{flight.Code}'s PR {own} has an open design question (card {design.Id}): answer it or dismiss it first", Class: MergeRefusals.DesignQuestion);
        }
        return null;
    }

    /// <summary>Opening a flight's PR: the flight not landed and every leg done (which clears by itself).</summary>
    public static VerbRefusal? OpenPr(FlightRow flight, IEnumerable<LegRow> legs)
    {
        if (flight.State == FlightState.Landed)
        {
            return new VerbRefusal($"{flight.Code} has landed");
        }
        return LegsNotDone(legs) is { Count: > 0 } open
            ? new VerbRefusal($"{flight.Code} has legs not done: {string.Join(", ", open)}", ClearsByItself: true)
            : null;
    }

    /// <summary>
    /// The refusal of <paramref name="verb"/> on a flight or leg target, or null when it has no predicate or nothing refuses.
    /// <paramref name="leg"/> is the leg a leg target names.
    /// </summary>
    public static VerbRefusal? For(string verb, FlightRow flight, LegRow? leg, IReadOnlyCollection<LegRow> legs, IReadOnlyCollection<CardRow> openCards, bool doneLegGoesRound = false) => verb switch
    {
        Verbs.StartReview => StartReview(flight, legs),
        Verbs.GoAround when leg is not null => GoAround(flight, leg, openCards, doneLegGoesRound),
        Verbs.StartLeg when leg is not null => StartLeg(flight, leg, legs),
        Verbs.HoldForFollowUp when leg is not null => HoldForFollowUp(flight, leg),
        Verbs.Merge or Verbs.RerunChecks => Merge(flight, legs, openCards),
        Verbs.OpenPr => OpenPr(flight, legs),
        Verbs.EnsureFollowUps => EnsureFollowUps(flight),
        _ => null,
    };
}
