using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>The five bounds past which work counts as stale (#736); each a node setting with a default (<see cref="NodeSettings.StaleKeys"/>).</summary>
public sealed record StaleBounds
{
    /// <summary>Hours a flight may stay open.</summary>
    public int FlightHours { get; init; } = NodeSettings.DefaultStaleFlightHours;

    /// <summary>Hours a flight's PR may sit open with green CI.</summary>
    public int PrHours { get; init; } = NodeSettings.DefaultStalePrHours;

    /// <summary>Hours a leg may sit rechecking.</summary>
    public int RecheckHours { get; init; } = NodeSettings.DefaultStaleRecheckHours;

    /// <summary>Hours a ringing card may stay open.</summary>
    public int CardHours { get; init; } = NodeSettings.DefaultStaleCardHours;

    /// <summary>How many holding-timeout cards a flight may have raised before its hold counts as repeated.</summary>
    public int Holds { get; init; } = NodeSettings.DefaultStaleHolds;

    /// <summary>Hours a flight may be held on a flight of a node that cannot be asked (#753), and how long a peer may fail before it is away (PIL1312): one fact, a node silent too long.</summary>
    public int UnreachableHours { get; init; } = NodeSettings.DefaultStaleUnreachableHours;

    /// <summary>The value of one of <see cref="NodeSettings.StaleKeys"/>; 0 for another key.</summary>
    public int Value(string key) => key switch
    {
        NodeSettings.StaleFlightHoursKey => FlightHours,
        NodeSettings.StalePrHoursKey => PrHours,
        NodeSettings.StaleRecheckHoursKey => RecheckHours,
        NodeSettings.StaleCardHoursKey => CardHours,
        NodeSettings.StaleHoldsKey => Holds,
        NodeSettings.StaleUnreachableHoursKey => UnreachableHours,
        _ => 0,
    };
}

/// <summary>What kind of work a <see cref="StaleItem"/> is.</summary>
public enum StaleKind
{
    Flight,
    PullRequest,
    Leg,
    Card,
    Hold,

    /// <summary>A flight held on a flight of a node that cannot be asked (#753).</summary>
    Unreachable,

    /// <summary>
    /// A leg gone stale on its go-arounds or its time flying (<see cref="StaleLegs.Why"/>), told apart from <see cref="Leg"/>, a leg
    /// rechecking too long: each has its own word and its own bound, so a raise for one no longer holds back the other (#809).
    /// </summary>
    LegStale,
}

/// <summary>One stale (or nearing) thing: what it is, how long, what it waits on now, the one action that moves it, and what happened since it last moved.</summary>
public sealed record StaleItem
{
    public required StaleKind Kind { get; init; }

    /// <summary>What it is about: a flight code, <c>PIL736 PR #12</c>, <c>PIL736/leg</c>, or a card id.</summary>
    public required string Subject { get; init; }

    /// <summary>The flight it belongs to; null for a card about nothing in a flight.</summary>
    public string? Flight { get; init; }

    public required TimeSpan Age { get; init; }

    /// <summary>The age in words: <c>19 h</c>, <c>2 d 4 h</c>.</summary>
    public required string AgeText { get; init; }

    /// <summary>What it waits on now, in a line (<c>job j3178, 2nd in the queue</c>).</summary>
    public required string WaitsOn { get; init; }

    /// <summary>The one action that moves it.</summary>
    public required string Action { get; init; }

    /// <summary>What happened since it last moved, oldest first, each with its local time.</summary>
    public required IReadOnlyList<string> Timeline { get; init; }

    /// <summary>Why it is stale, in one line.</summary>
    public required string Cause { get; init; }

    /// <summary>
    /// What backs the cause, for the digest and the watchtower brief only (a stale leg's table of check runs, #752); null when the
    /// cause says it all. Kept out of <see cref="Summary"/>, which a flight's page shows as one line.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>The timeline and the cause as one text.</summary>
    public string Summary => Timeline.Count == 0 ? Cause : $"{string.Join("; ", Timeline)}. {Cause}";

    /// <summary>The bound it passes, or is half way to, in words (<c>12 h</c>, <c>2 holds</c>).</summary>
    public required string Bound { get; init; }

    /// <summary>How long its flight has not moved (now minus its last move); null for an item that is not about a flight's progress (a card).</summary>
    public TimeSpan? Idle { get; init; }

    /// <summary>The line the digest and the brief use.</summary>
    public string Line => $"{Subject} {Kind.ToString().ToLowerInvariant()} {AgeText} (bound {Bound}): waits on {WaitsOn}. Next: {Action}.";
}

/// <summary>What <see cref="Staleness.Read"/> found: what is past a bound (oldest first) and what is past half of one.</summary>
public sealed record StalenessReading(IReadOnlyList<StaleItem> Stale, IReadOnlyList<StaleItem> Nearing);

/// <summary>
/// A pure reading of what has gone stale (#736; a flight on the owner's hold is skipped, it is parked on purpose and the digest and summary say so; a flight
/// waiting its turn (PIL1422) or held on a connected flight still waited on (PIL1458) or only just landed (#2135), see <see cref="HeldOnConnection"/>, or waiting for the PR that holds its fix (#2167), gets no flight or PR item): no I/O, the time passed in. A flight open too long, a PR with green CI open too long, a
/// leg rechecking too long, a card ringing too long, a hold that passed its timeout more than once.
/// </summary>
public static class Staleness
{
    public static StalenessReading Read(
        IReadOnlyList<FlightRow> flights, IReadOnlyList<LegRow> legs, IReadOnlyList<CardRow> cards, IReadOnlyList<JobRow> jobs,
        PullRequestsRow? pullRequests, DateTimeOffset now, StaleBounds bounds, TimeZoneInfo? zone = null, IReadOnlyList<SleptSpan>? slept = null)
    {
        zone ??= TimeZoneInfo.Local;
        // Every age below is awake time (#1889): the span the machine slept is left out and named after the age.
        TimeSpan Awake(DateTimeOffset from) => AwakeTime.Between(from, now, slept);
        string Aged(DateTimeOffset from) => AwakeTime.Say(from, now, slept, Say);
        var stale = new List<StaleItem>();
        var nearing = new List<StaleItem>();

        void Add(StaleItem item, TimeSpan bound)
        {
            if (item.Age >= bound)
            {
                stale.Add(item);
            }
            else if (item.Age >= bound / 2)
            {
                nearing.Add(item);
            }
        }

        // A held flight is waiting on its owner on purpose, so it is never read as stale or nearing it.
        foreach (var flight in flights.Where(f => InAir(f) && f.OnHold is null))
        {
            var mine = legs.Where(l => l.Flight == flight.Code).OrderBy(l => l.Order).ToList();
            var flightCards = CardsOf(flight.Code, cards);
            var (events, last) = Events(flight, mine, flightCards, pullRequests, zone);
            var lastMove = last.At;
            var idle = Awake(lastMove);
            string[] Timeline() => [.. events.Where(e => e.At >= lastMove).OrderBy(e => e.At).Select(e => $"{Local(e.At, zone)} {e.Text}")];

            // The flight open too long, and not moving: one that moved within half the bound (a leg started minutes ago) is at work, not
            // stale, however long it has been open. Its row read "stale · no progress for 12 m" for flights released from a hold and
            // flying again (SE1, 2026-11-09): a mark that says it moved in the same breath as it says it is stuck.
            // The clock starts at the later of its creation and its admission (PIL1422, like CiBudgets' red clock): AdmittedAt is the latest
            // admission, so a later wait (an Opus-cap wait mid-flight) overwrites it, which errs toward fewer stale readings.
            // PIL1458: a release from a Held state (ReleasedAt) restarts it too, the latest of the three.
            var clockStart = new[] { flight.CreatedAt, flight.AdmittedAt ?? flight.CreatedAt, flight.ReleasedAt ?? flight.CreatedAt }.Max();
            var openFor = Awake(clockStart);
            var (waits, action) = Waits(flight, mine, flightCards, jobs, pullRequests, flights, now, slept);
            // A flight waiting its turn for admission is in line, not stuck: no flight item (a stuck holder has its own). Nor is one held on
            // a connected flight still waited on (PIL1458): the flight it connects from has its own line when stuck. Nor one whose connected
            // flight has only just landed (#2135): its release is on its way.
            // Nor one that waits for the PR that holds its whole fix (#2167): the PR is not the flight's to move.
            var parked = WaitsItsTurn(flight, mine) || HeldOnConnection(flight, flights, now, slept) || FlightWaiting.WaitsForFixPr(flight);
            if (!parked && idle >= TimeSpan.FromHours(bounds.FlightHours) / 2)
            {
                Add(new StaleItem
                {
                    Kind = StaleKind.Flight, Subject = flight.Code, Flight = flight.Code, Age = openFor, AgeText = Aged(clockStart), WaitsOn = waits, Action = action,
                    Timeline = Timeline(), Cause = clockStart > flight.CreatedAt
                        ? $"open {Aged(clockStart)} since {(flight.ReleasedAt is { } rel && rel >= clockStart ? "it was released" : "its turn came")}, created {Aged(flight.CreatedAt)} ago, waiting on {waits}"
                        : $"open {Aged(clockStart)}, waiting on {waits}", Bound = Hours(bounds.FlightHours), Idle = idle,
                }, TimeSpan.FromHours(bounds.FlightHours));
            }

            // Its PR open with green CI (not while the flight waits its turn: in line, nothing is stuck).
            if (!parked && flight.PullRequest is { } number && PullRequestFor(flight, pullRequests) is var pr && IsGreen(pr) && OpenSince(flight, pr, flightCards) is { } opened)
            {
                // A PR that waited out a hold is not stale the moment it is released: it counts from the later of its opening and the release.
                var prFrom = flight.ReleasedAt is { } released && released > opened ? released : opened;
                var prAge = Awake(prFrom);
                Add(new StaleItem
                {
                    Kind = StaleKind.PullRequest, Subject = $"{flight.Code} PR #{number}", Flight = flight.Code, Age = prAge, AgeText = Aged(prFrom), WaitsOn = waits, Action = action,
                    Timeline = Timeline(), Cause = $"PR #{number} has been open {Aged(prFrom)} with green CI, waiting on {waits}", Bound = Hours(bounds.PrHours), Idle = idle,
                }, TimeSpan.FromHours(bounds.PrHours));
            }

            // A repeated hold: holding-timeout cards raised for the flight since its current hold began. A hold that has ended
            // is no longer stale, however often it timed out before.
            var timeouts = flight.Holding is { } holding
                ? flightCards.Where(c => c.Kind == LegCommander.HoldingTimeoutKind && c.At >= holding.Since).OrderBy(c => c.At).ToList()
                : [];
            if (timeouts.Count > 0 && bounds.Holds > 0 && flight.Holding is { } heldNow)
            {
                var since = heldNow.Since;
                var holdAge = Awake(since);
                var half = (bounds.Holds + 1) / 2;
                var item = new StaleItem
                {
                    Kind = StaleKind.Hold, Subject = flight.Code, Flight = flight.Code, Age = holdAge, AgeText = Aged(since), WaitsOn = waits, Action = action,
                    Timeline = Timeline(),
                    Cause = $"its hold passed the timeout {timeouts.Count} {(timeouts.Count == 1 ? "time" : "times")}, waiting on {waits}",
                    Bound = bounds.Holds == 1 ? "1 hold" : $"{bounds.Holds} holds",
                    Idle = idle,
                };
                if (timeouts.Count >= bounds.Holds)
                {
                    stale.Add(item);
                }
                else if (timeouts.Count >= half)
                {
                    nearing.Add(item);
                }
            }

            // A hold on a flight of a node that has not answered for more than the bound (#753): it names the node and says how long,
            // and the way out is the disconnect.
            foreach (var peer in flight.PeerConnections.Where(c => c.UnreachableSince is not null).OrderBy(c => c.UnreachableSince))
            {
                if (peer.UnreachableSince is not { } unreachableSince)
                {
                    continue;
                }
                var off = Awake(unreachableSince);
                var disconnect = $"disconnect {flight.Code} from {peer.Code} (mcp__pilot__flight_disconnect {flight.Code} {peer.Code}), or bring {peer.Node} back onto the LAN";
                Add(new StaleItem
                {
                    Kind = StaleKind.Unreachable, Subject = flight.Code, Flight = flight.Code, Age = off, AgeText = Aged(unreachableSince),
                    WaitsOn = $"{peer.Code} on {peer.Node}, which has not been on the LAN since {Local(peer.UnreachableSince.Value, zone)}", Action = disconnect,
                    Timeline = Timeline(), Cause = $"{peer.Node} has been unreachable for {Aged(unreachableSince)}, so {flight.Code} is held on {peer.Code}", Idle = idle,
                    Bound = Hours(bounds.UnreachableHours),
                }, TimeSpan.FromHours(bounds.UnreachableHours));
                break;
            }

            // A leg past the go-around or flying limits (#752): the leg-stale card's table of check runs is its detail, so the digest
            // and the brief show why without the job logs; the flight's one-line summary leaves it out. Read from the card, or built without logs while no card is raised yet.
            var goneStale = new HashSet<string>(StringComparer.Ordinal);
            foreach (var leg in mine.Where(l => l.State == LegState.Flying))
            {
                if (StaleLegs.Why(leg, now, slept) is not { } why)
                {
                    continue;
                }
                var checks = jobs.Where(j => j.Kind == JobKind.Check
                    && string.Equals(j.Flight, leg.Flight, StringComparison.OrdinalIgnoreCase) && string.Equals(j.Leg, leg.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                goneStale.Add(leg.Name);
                var subject = $"{flight.Code}/{leg.Name}";
                var card = cards.FirstOrDefault(c => c.Kind == LegWatch.LegStale && c.Subject == $"{Verbs.FlightTarget(flight.Code)}/{leg.Name}");
                var table = card?.Detail ?? (checks.Length == 0 ? "no check has run for this leg yet" : StaleLegs.Table(checks, null, leg.Check ?? "", readLogs: false));
                // The age is the time flown (#2172), the same sum the card's words are made from.
                var flown = StaleLegs.Flown(leg, now, slept);
                stale.Add(new StaleItem
                {
                    Kind = StaleKind.LegStale, Subject = subject, Flight = flight.Code, Age = flown.Awake, AgeText = flown.Say(Say), WaitsOn = waits, Action = action,
                    Timeline = Timeline(), Cause = $"{subject} is stale: {why}{(card is null ? "" : $" (card {card.Id})")}", Detail = $"Its check runs:\n{table}",
                    Bound = $"{StaleLegs.MostGoArounds.ToString(CultureInfo.InvariantCulture)} go-arounds or {Say(StaleLegs.MostFlying)} flown",
                });
            }

            // A leg rechecking too long (a leg already stale above is listed once, with its check runs).
            foreach (var leg in mine.Where(l => l is { State: LegState.Flying, Recheck: { Outcome: null } } && !goneStale.Contains(l.Name)))
            {
                if (leg.Recheck is not { } recheck)
                {
                    continue;
                }
                var age = Awake(recheck.Since);
                var (legWaits, legAction) = RecheckWaits(flight, leg, jobs);
                Add(new StaleItem
                {
                    Kind = StaleKind.Leg, Subject = $"{flight.Code}/{leg.Name}", Flight = flight.Code, Age = age, AgeText = Aged(recheck.Since), WaitsOn = legWaits, Action = legAction,
                    Timeline = Timeline(), Cause = $"rechecking `{recheck.Check}` for {Aged(recheck.Since)}, waiting on {legWaits}", Bound = Hours(bounds.RecheckHours), Idle = idle,
                }, TimeSpan.FromHours(bounds.RecheckHours));
            }
        }

        // A card ringing too long.
        foreach (var card in cards.Where(c => c is { Bin: CardBin.Ring, State: CardState.Open }))
        {
            var age = Awake(card.At);
            var choice = card.Choices.FirstOrDefault()?.Label;
            Add(new StaleItem
            {
                Kind = StaleKind.Card, Subject = card.Id, Flight = FlightOf(card.Subject), Age = age, AgeText = Aged(card.At),
                WaitsOn = $"you: card {card.Id} rings, {card.Title}",
                Action = choice is null ? $"answer or dismiss card {card.Id} (pilot cards)" : $"press \"{choice}\" on card {card.Id}, or dismiss it",
                Timeline = [$"{Local(card.At, zone)} card {card.Id} raised: {card.Title}"],
                Cause = $"card {card.Id} ({card.Kind}) has rung for {Aged(card.At)} with no answer", Bound = Hours(bounds.CardHours),
            }, TimeSpan.FromHours(bounds.CardHours));
        }

        return new StalenessReading([.. stale.OrderByDescending(i => i.Age)], [.. nearing.OrderByDescending(i => i.Age)]);
    }

    /// <summary>An age in words: <c>35 m</c>, <c>19 h</c>, <c>2 d 4 h</c>.</summary>
    public static string Say(TimeSpan span) => Waited.Coarse(span);

    private static string Hours(int hours) => $"{hours.ToString(CultureInfo.InvariantCulture)} h";

    private static string Local(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string? FlightOf(string subject) => subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
        ? subject[Verbs.FlightTargetPrefix.Length..].Split('/')[0] : null;

    private static PullRequestRow? PullRequestFor(FlightRow flight, PullRequestsRow? read) =>
        read?.PullRequests.FirstOrDefault(p => p.Flight == flight.Code || (p.Number == flight.PullRequest && p.Repo == flight.Repo));

    private static bool IsGreen(PullRequestRow? pr) => pr is not null
        && (pr.Kind is PullRequestKind.Ready or PullRequestKind.RebaseOnly or PullRequestKind.Armed or PullRequestKind.InMergeQueue
            || (pr.ChecksTotal > 0 && pr.ChecksDone >= pr.ChecksTotal && pr.FailedCheck is null && pr.Kind is not (PullRequestKind.ChecksFailed or PullRequestKind.Conflicts)));

    private static DateTimeOffset? OpenSince(FlightRow flight, PullRequestRow? pr, List<CardRow> cards) =>
        pr?.CreatedAt ?? cards.Where(c => c.Kind == LegCommander.PrReady).Select(c => (DateTimeOffset?)c.At).Min();

    // Who closes a card that no one answered: the node (a sweep, a replacement) and GitHub (the PR was merged or closed there).
    private const string ClosedByNode = "node";
    private const string ClosedByGitHub = "github";

    /// <summary>Whether the flight waits its turn for admission (its repo held by another flight, or the Opus cap): in line, not stuck.</summary>
    public static bool WaitsItsTurn(FlightRow flight, IReadOnlyList<LegRow> legs) =>
        FlightPhases.Of(flight, legs.Where(l => l.Flight == flight.Code)) == FlightPhase.Queued;

    /// <summary>
    /// PIL1458: whether the flight is Held on a connected flight that is still waited on: a connected code whose row here is in the air (not landed, folded or moved),
    /// or any peer wait (a peer that does not answer keeps its #753 Unreachable item). A connection with no row or a row not in the air does not count, nor does a package
    /// wait (PackageWatch has its own late card), so those keep the stale reading.
    /// </summary>
    public static bool HeldOnLiveConnection(FlightRow flight, IReadOnlyList<FlightRow> flights) =>
        flight.State == FlightState.Held
        && (flight.PeerConnections.Length > 0
            || flight.Connections.Any(code => flights.Any(f => f.Code == code && InAir(f))));

    /// <summary>
    /// #2135: how long after a connected flight landed the flight held on it is still read as about to be released. A landing releases it
    /// at once, and the sweep of <see cref="PeerConnectionWatch"/> is what catches one it missed; a sweep's turn is its delay plus the time
    /// it takes to ask the peers and get the lock, so one interval is not enough.
    /// </summary>
    public static readonly TimeSpan ReleaseGrace = 3 * PeerConnectionWatch.DefaultInterval;

    /// <summary>
    /// #2135: whether the flight is still Held though a flight it connects from landed less than <see cref="ReleaseGrace"/> ago, in time the
    /// machine was awake (<paramref name="slept"/>). One such connection is enough, so the latest landing counts. A connection with no row
    /// here, or a flight moved to another node (it has a landing time, but no release is on its way for that), gives no grace.
    /// </summary>
    public static bool ReleaseOnItsWay(FlightRow flight, IReadOnlyList<FlightRow> flights, DateTimeOffset now, IReadOnlyList<SleptSpan>? slept = null) =>
        flight.State == FlightState.Held
        && flight.Connections.Any(code => flights.Any(f => f.Code == code && f.MovedTo is null
            && f.LandedAt is { } at && AwakeTime.Between(at, now, slept) < ReleaseGrace));

    /// <summary>
    /// Whether a connection explains the hold, so the flight is neither stale nor woken for: <see cref="HeldOnLiveConnection"/> or
    /// <see cref="ReleaseOnItsWay"/>.
    /// </summary>
    public static bool HeldOnConnection(FlightRow flight, IReadOnlyList<FlightRow> flights, DateTimeOffset now, IReadOnlyList<SleptSpan>? slept = null) =>
        HeldOnLiveConnection(flight, flights) || ReleaseOnItsWay(flight, flights, now, slept);

    private sealed record Event(DateTimeOffset At, string Text);

    /// <summary>A flight that has not landed, folded into another or moved to another node: the only kind staleness and last moves read.</summary>
    public static bool InAir(FlightRow flight) => flight is { State: not FlightState.Landed, FoldedInto: null, MovedTo: null };

    /// <summary>
    /// A flight's last real activity: when it happened and its words (<c>review passed</c>, <c>leg parser finished</c>). It is the same last
    /// move the stale items measure from, so a row and a stale line never disagree. Null for a flight that landed, folded or moved.
    /// </summary>
    public static (DateTimeOffset At, string Text)? LastMove(
        FlightRow flight, IReadOnlyList<LegRow> legs, IReadOnlyList<CardRow> cards, PullRequestsRow? pullRequests, TimeZoneInfo? zone = null)
    {
        if (!InAir(flight))
        {
            return null;
        }
        var mine = legs.Where(l => l.Flight == flight.Code).OrderBy(l => l.Order).ToList();
        var flightCards = CardsOf(flight.Code, cards);
        var (_, last) = Events(flight, mine, flightCards, pullRequests, zone ?? TimeZoneInfo.Local);
        return (last.At, last.Text);
    }

    /// <summary>
    /// The cards about the flight or one of its legs. The target is made once, not per card: made per card, for every flight in the air and at
    /// every look, these were a quarter of all the node allocated (DE1, 2026-12-31).
    /// </summary>
    private static List<CardRow> CardsOf(string code, IReadOnlyList<CardRow> cards)
    {
        var target = Verbs.FlightTarget(code);
        var mine = new List<CardRow>();
        foreach (var card in cards)
        {
            if (card.Subject.StartsWith(target, StringComparison.Ordinal) && (card.Subject.Length == target.Length || card.Subject[target.Length] == '/'))
            {
                mine.Add(card);
            }
        }
        return mine;
    }

    // The flight's happenings, and the last one that moved it (a leg start or finish, a card answered, a review verdict, the PR opening, its
    // creation). A push and a check finishing are deliberately not moves here:
    //  - no row holds the time of a push (the PR's UpdatedAt also moves on a comment, a label or a bot, so it would hide a still flight);
    //  - a check finishing says nothing about progress: a leg whose check fails again and again finishes a check every time, and that
    //    loop is the stale case (#752), not a flight that moves. A check that passes ends its leg, and the leg's finish is the move;
    //  - a leg's recheck finishing is the same (a recheck keeps only when it began).
    private static (List<Event> Events, Event LastMove) Events(FlightRow flight, List<LegRow> legs, List<CardRow> cards, PullRequestsRow? pullRequests, TimeZoneInfo zone)
    {
        var created = new Event(flight.CreatedAt, "flight created");
        var events = new List<Event> { created };
        var moves = new List<Event> { created };
        void Move(DateTimeOffset at, string text)
        {
            var e = new Event(at, text);
            events.Add(e);
            moves.Add(e);
        }
        if (flight.AdmittedAt is { } admitted && admitted > flight.CreatedAt)
        {
            Move(admitted, "got its turn (admission wait ended)");
        }
        if (flight.ReleasedAt is { } releasedAt && releasedAt > flight.CreatedAt)
        {
            Move(releasedAt, "released: no longer held on a connected flight");
        }
        foreach (var leg in legs)
        {
            if (leg.StartedAt is { } started)
            {
                Move(started, $"leg {leg.Name} started");
            }
            if (leg.FinishedAt is { } finished)
            {
                Move(finished, $"leg {leg.Name} {leg.State.ToString().ToLowerInvariant()}");
            }
            if (leg.Recheck is { } recheck)
            {
                events.Add(new Event(recheck.Since, $"leg {leg.Name} began rechecking `{recheck.Check}`"));
            }
        }
        if (PullRequestFor(flight, pullRequests)?.CreatedAt is { } opened)
        {
            Move(opened, $"PR #{flight.PullRequest} opened");
        }
        if (flight.Review is { } review)
        {
            Move(review.FinishedAt ?? review.StartedAt, review.FinishedAt is null ? "review started" : $"review {(review.State == ReviewState.Passed ? "passed" : "asked for changes")}");
        }
        if (flight.Holding is { } holding)
        {
            events.Add(new Event(holding.Since, $"hold began: {holding.Reason}"));
        }
        // A card a person or a session answered counts as a move; one the node closed on its own, one GitHub closed (a PR merged or
        // closed there: nobody answered it), or a handled record, does not.
        foreach (var card in cards.Where(c => c is { State: CardState.Closed, ClosedAt: not null } && c.Bin != CardBin.Handled && c.ClosedBy is not (ClosedByNode or ClosedByGitHub)))
        {
            if (card.ClosedAt is { } closedAt)
            {
                Move(closedAt, $"card {card.Id} answered");
            }
        }
        foreach (var card in cards.Where(c => c.Kind == LegCommander.HoldingTimeoutKind))
        {
            events.Add(new Event(card.At, $"holding-timeout card {card.Id} raised, the hold passed its timeout"));
        }
        foreach (var card in cards.Where(c => c.Bin == CardBin.Ring && c.State == CardState.Open && c.Kind != LegCommander.HoldingTimeoutKind))
        {
            events.Add(new Event(card.At, $"card {card.Id} rang: {card.Title}"));
        }
        // The latest move; of equal times the one added last (a verdict after the leg that asked for it).
        return (events, moves.Select((e, i) => (e, i)).OrderBy(x => x.e.At).ThenBy(x => x.i).Last().e);
    }

    // What a flight waits on now, and the one action that moves it, in the order of what is nearest to hand.
    /// <summary>What a flight waits on now, in a line, as a stale item says it.</summary>
    public static string WaitsOn(FlightRow flight, IReadOnlyList<LegRow> legs, IReadOnlyList<CardRow> cards, IReadOnlyList<JobRow> jobs, PullRequestsRow? pullRequests, IReadOnlyList<FlightRow> flights,
        DateTimeOffset now, IReadOnlyList<SleptSpan>? slept = null)
    {
        var target = Verbs.FlightTarget(flight.Code);
        return Waits(flight, [.. legs.Where(l => l.Flight == flight.Code).OrderBy(l => l.Order)],
            [.. cards.Where(c => c.Subject == target || c.Subject.StartsWith(target + "/", StringComparison.Ordinal))], jobs, pullRequests, flights, now, slept).Waits;
    }

    // An action names a press by its MCP tool or its card's button, never as a shell command: the watchtower copies the shape it reads,
    // and a shell's quoting of pilot's path can miss a permission rule (#1691). Reading commands (pilot status, pilot sessions) stay shell.
    private static (string Waits, string Action) Waits(FlightRow flight, List<LegRow> legs, List<CardRow> cards, IReadOnlyList<JobRow> jobs, PullRequestsRow? pullRequests, IReadOnlyList<FlightRow> flights,
        DateTimeOffset now, IReadOnlyList<SleptSpan>? slept)
    {
        if (legs.FirstOrDefault(l => l is { State: LegState.Flying, Recheck: { Outcome: null } }) is { } rechecking)
        {
            return RecheckWaits(flight, rechecking, jobs);
        }
        if (flight.Holding is { } holding)
        {
            var card = cards.FirstOrDefault(c => c.Kind == LegCommander.HoldingTimeoutKind && c.State == CardState.Open);
            return ($"a hold ({holding.Reason}), since {holding.Since.ToUniversalTime():HH:mm} UTC",
                card is null ? $"clear the hold (mcp__pilot__flight_clear {flight.Code}) or merge it as it is" : $"press \"Merge as it is\" on card {card.Id}");
        }
        if (flight.Review is { State: ReviewState.Reviewing } reviewing)
        {
            return ($"a review round (reviewer {reviewing.Reviewer})", $"wait for {reviewing.Reviewer}, or look at its session (pilot sessions)");
        }
        if (flight.State == FlightState.Held)
        {
            var waiting = FlightWaiting.For(flight);
            if (HeldOnLiveConnection(flight, flights))
            {
                return ($"a connected flight ({(waiting.Length > 0 ? waiting : "none named")})",
                    "wait for it to land (its own stale line says if it is stuck), or disconnect it if the connection is no longer needed (mcp__pilot__flight_disconnect)");
            }
            if (flight.Connections.Length == 0 && flight.PackageWaits.Length > 0)
            {
                // Held on package waits only (the producer landed and left Connections): the hold is right until nuget.org lists the package.
                return ($"a package ({waiting}) to be listed on nuget.org",
                    $"wait for the package to be published (PackageWatch raises its own card when it is late), or look at the flight (pilot status {flight.Code})");
            }
            if (ReleaseOnItsWay(flight, flights, now, slept))
            {
                // Other stale items of the flight print this too, so it advises no press: a disconnect would drop the package wait the
                // landing is about to add.
                return ($"a connected flight ({(waiting.Length > 0 ? waiting : "none named")}) that has just landed: this one is being released",
                    "nothing to press: the landing or the next sweep releases it within minutes");
            }
            if (flight.Connections.Length > 0)
            {
                // No live connection: each flight it connects from landed or is gone, yet this one was never released.
                var gone = flight.Connections.Select(code => flights.FirstOrDefault(f => f.Code == code) is { } row
                    ? row.LandedAt is { } at ? $"{code} landed {at.ToUniversalTime():yyyy-MM-dd HH:mm} UTC" : $"{code} is no longer in the air"
                    : $"{code} has no row on this node").ToList();
                var disconnects = string.Join("; ", flight.Connections.Select(code => $"mcp__pilot__flight_disconnect {flight.Code} {code}"));
                return ($"a connected flight ({(waiting.Length > 0 ? waiting : "none named")}): {string.Join(", ", gone)}, but the flight was never released",
                    flight.Connections.Length == 1 ? $"release it with {disconnects}" : $"release it with one disconnect per connection: {disconnects}");
            }
            // Held with no connection and no package wait: nothing to name here, so the later waits (a card, a PR) answer.
        }
        if (cards.FirstOrDefault(c => c is { Bin: CardBin.Ring, State: CardState.Open }) is { } ringing)
        {
            return ($"a ringing card ({ringing.Id}: {ringing.Title})", $"answer card {ringing.Id}");
        }
        if (FlightWaiting.WaitsForFixPr(flight) && flight.PlannerAsks?.FixPr is { } fix)
        {
            return ($"{fix.Text()} to merge, which holds its whole fix", $"see PR #{fix.Number}; the flight needs no press while it is open");
        }
        if (WaitsItsTurn(flight, legs) && FlightPhases.QueuedWhy(flight, legs) is { } why)
        {
            return (why.StartsWith("waiting for ", StringComparison.Ordinal) ? why["waiting for ".Length..] : why,
                $"it starts once admitted (pilot status {flight.Code}); a stuck holder has its own stale line");
        }
        if (legs.FirstOrDefault(l => l.State == LegState.Flying) is { } flying)
        {
            // #262: a flying leg whose job runs says the job and its reading, so a long job reads as working.
            if (jobs.FirstOrDefault(j => !j.IsMirror && j.Flight == flight.Code && (j.Leg is null || j.Leg == flying.Name) && j.State == JobState.Running) is { } flyingJob)
            {
                var said = flyingJob.ProgressSoFar() is { } reading ? $": {reading}" : "";
                return ($"leg {flying.Name} flying, job {flyingJob.Id} running{said}", $"look at job {flyingJob.Id} (pilot job {flyingJob.Id}), or ask its worker how it goes (mcp__pilot__say {flight.Code}/{flying.Name})");
            }
            return ($"leg {flying.Name} flying", $"ask its worker how it goes (mcp__pilot__say {flight.Code}/{flying.Name})");
        }
        if (legs.FirstOrDefault(l => l.State == LegState.Planned) is { } planned)
        {
            return ($"leg {planned.Name} {(planned.Queued is { } queued ? $"is next, {AdmissionReasons.Short(queued)}" : "to start")}", "start the next leg (mcp__pilot__leg_start), or see what it waits for");
        }
        if (flight.PullRequest is { } pr)
        {
            return ($"PR #{pr} to be merged", $"merge PR #{pr}");
        }
        return ("nothing named", $"look at the flight (pilot status {flight.Code})");
    }

    // A rechecking leg waits on the job that reruns its check: its place in the queue when it is queued.
    private static (string Waits, string Action) RecheckWaits(FlightRow flight, LegRow leg, IReadOnlyList<JobRow> jobs)
    {
        var mine = jobs.Where(j => !j.IsMirror && j.Flight == flight.Code && (j.Leg is null || j.Leg == leg.Name) && j.State is JobState.Queued or JobState.Running)
            .OrderBy(j => j.State == JobState.Running ? 0 : 1).FirstOrDefault();
        if (mine is { State: JobState.Queued } queued)
        {
            var line = jobs.Where(j => !j.IsMirror && j.State == JobState.Queued).OrderBy(j => j.QueuedAt ?? j.StartedAt).ThenBy(j => j.Id, StringComparer.Ordinal).ToList();
            var place = line.FindIndex(j => j.Id == queued.Id) + 1;
            return ($"job {queued.Id}, {Ordinal(place)} in the queue", $"wait for the queue ahead of job {queued.Id} (pilot jobs), or cancel a job ahead of it");
        }
        if (mine is { State: JobState.Running } running)
        {
            var said = running.ProgressSoFar() is { } reading ? $": {reading}" : "";
            return ($"job {running.Id}, running{said}", $"wait for job {running.Id} to end (pilot job {running.Id})");
        }
        return ("its recheck job, which the node does not list", $"finish the leg again (pilot leg finish done) or go around {flight.Code}/{leg.Name}");
    }

    private static string Ordinal(int n) => n switch
    {
        1 => "1st",
        2 => "2nd",
        3 => "3rd",
        _ => $"{n}th",
    };
}

/// <summary>The 'Gone stale' section of the digest, the watchtower brief and the summary's records (#736 point 1).</summary>
public static class StaleSection
{
    public const string Heading = "Gone stale";

    /// <summary>What the node holds, read against <paramref name="bounds"/>: of its cards those that every machine may be told of, as all three of the texts it goes into are read on others too.</summary>
    public static IReadOnlyList<StaleItem> Read(NodeState state, DateTimeOffset now, StaleBounds bounds, TimeZoneInfo? zone = null) =>
        Staleness.Read(state.Flights(), state.Legs(), state.CardsForAll(), state.Jobs(), state.PullRequests(), now, bounds, zone, state.Slept()).Stale;

    /// <summary>One item in a line: its age, what it waits on, the action that moves it and the quoted summary.</summary>
    public static string Line(StaleItem item, IReadOnlyList<FlightRow>? flights = null)
    {
        var word = item.Kind switch
        {
            StaleKind.Leg => "rechecking",
            // A stale leg's age is the time it has flown, not the time it has been stale (#2172).
            StaleKind.LegStale => "stale, flown",
            StaleKind.Card => "ringing",
            StaleKind.Hold => "holding",
            StaleKind.Unreachable => "held on an unreachable node",
            _ => "open",
        };
        var summary = item.Summary.ReplaceLineEndings(" ").Replace('"', '\'');
        var raise = flights?.FirstOrDefault(f => f.Code == item.Flight)?.StaleRaises?.LastOrDefault(r => r.Bound == StaleWatch.BoundKey(item.Kind));
        var raised = raise is null ? "" : $" ({raise.Note})";
        var detail = item.Detail is { } more ? $" {more.ReplaceLineEndings(" ").Replace('"', '\'')}" : "";
        var still = item.Idle is { } idle ? $" no progress for {Staleness.Say(idle)}," : "";
        return $"- {item.Subject}, {word} {item.AgeText}{raised}:{still} waiting on {item.WaitsOn}. Next: {item.Action}. \"{summary}\"{detail}";
    }

    /// <summary>The heading and a line per item, oldest first, as lines; empty when nothing is stale.</summary>
    public static IEnumerable<string> Lines(IReadOnlyList<StaleItem> items, IReadOnlyList<FlightRow>? flights = null)
    {
        if (items.Count == 0)
        {
            yield break;
        }
        yield return $"{Heading}:";
        foreach (var item in items)
        {
            yield return Line(item, flights);
        }
    }
}
