using System.Globalization;

namespace Pilot.Contracts;

/// <summary>
/// Where a flight is, in the owner's words (#1891): the one model for a flight's place, read from its row and its legs by
/// <see cref="FlightPlaces.Of"/>. It needs no words to decide; <see cref="FlightPlaces"/> has the words. The old
/// <see cref="FlightPhase"/> stays until the surfaces have moved to this.
/// </summary>
public enum FlightPlace
{
    /// <summary>A leg of it is flying.</summary>
    Flying,

    /// <summary>Its review is running.</summary>
    InReview,

    /// <summary>No leg has flown yet (or none is planned): it waits to take off.</summary>
    AtTheGate,

    /// <summary>Some legs have flown and some are still to fly.</summary>
    Layover,

    /// <summary>Every leg is done and it waits for what follows: its PR, its review or its merge.</summary>
    Circling,

    /// <summary>The owner's hold is on it.</summary>
    OnHold,

    /// <summary>Its work is in.</summary>
    Landed,

    /// <summary>It was handed to another node, which flies it now.</summary>
    Moved,
}

/// <summary>A place's line (<see cref="FlightPlaces.Describe"/>): the word, what is next, what it waits for, since when, and the whole admission reason.</summary>
public sealed record FlightPlaceLine
{
    /// <summary>The place.</summary>
    public required FlightPlace Place { get; init; }

    /// <summary>What is next as a noun phrase (<c>repos-page</c>, <c>its plan</c>, <c>its review</c>); null when nothing is.</summary>
    public string? Next { get; init; }

    /// <summary>What it waits for as a clause with no brackets (<c>waiting for PIL1856 on SE1</c>); null when it waits for nothing.</summary>
    public string? WaitsFor { get; init; }

    /// <summary>Since when it is in this place or waits; null when not known.</summary>
    public string? Since { get; init; }

    /// <summary>PIL1749: <c>last asked 05:46</c> when the node has not asked admission for twice <see cref="FlightPhases.QueuedRefresh"/>; null otherwise.</summary>
    public string? LastAsked { get; init; }

    /// <summary>The whole admission reason as stored, for the tooltip; null when admission does not hold it.</summary>
    public string? WholeReason { get; init; }

    /// <summary>The place's word in sentence case (<c>Layover</c>).</summary>
    public string Word => FlightPlaces.Word(Place);

    /// <summary>The place's tooltip: one sentence on what it means.</summary>
    public string Tooltip => FlightPlaces.Tooltip(Place);

    /// <summary>What is next and what it waits for, <c>repos-page is next, waiting for PIL1856 on SE1</c>; null when it has neither.</summary>
    public string? Body =>
        string.Join(", ", new[] { Next is { } n ? $"{n} is next" : null, WaitsFor }.OfType<string>()) is { Length: > 0 } body ? body : null;

    /// <summary><c>since 19:55</c>, with <c>, last asked 05:46</c> when the node has not asked admission lately; null when the since is not known.</summary>
    public string? SinceText => Since is null ? null : $"since {Since}{(LastAsked is null ? "" : $", {LastAsked}")}";

    /// <summary>Everything after the word in <see cref="Header"/>, <c>repos-page is next, waiting for PIL1856 on SE1 (since 19:55)</c>; null when there is nothing.</summary>
    public string? Detail() => Body is { } body ? $"{body}{(SinceText is { } since ? $" ({since})" : "")}" : SinceText;

    /// <summary><c>Layover · repos-page is next, waiting for PIL1856 on SE1 (since 19:55)</c>: the form of a header.</summary>
    public string Header()
    {
        return Detail() is { } detail ? $"{Word} · {detail}" : Word;
    }

    /// <summary><c>Layover · repos-page is next, waiting for PIL1856 on SE1, since 19:55</c>: the form for use inside brackets, which never nests one.</summary>
    public string Bracketed()
    {
        var body = Body;
        return body is null
            ? SinceText is { } s ? $"{Word} · {s}" : Word
            : $"{Word} · {body}{(SinceText is { } since ? $", {since}" : "")}";
    }
}

/// <summary>One count by place: <c>2 flying · 1 in review · 3 at the gate · 1 on layover · 1 circling · 1 on hold</c>, zero counts left out. Landed and moved flights are in none.</summary>
public readonly record struct FlightPlaceCounts(int Flying, int InReview, int AtTheGate, int Layover, int Circling, int OnHold)
{
    /// <summary>Counts each flight once, by <see cref="FlightPlaces.Of"/>.</summary>
    public static FlightPlaceCounts Of(IEnumerable<FlightRow> flights, IEnumerable<LegRow> legs)
    {
        var all = legs as IReadOnlyCollection<LegRow> ?? [.. legs];
        int flying = 0, review = 0, gate = 0, layover = 0, circling = 0, hold = 0;
        foreach (var flight in flights)
        {
            switch (FlightPlaces.Of(flight, all))
            {
                case FlightPlace.Flying: flying++; break;
                case FlightPlace.InReview: review++; break;
                case FlightPlace.AtTheGate: gate++; break;
                case FlightPlace.Layover: layover++; break;
                case FlightPlace.Circling: circling++; break;
                case FlightPlace.OnHold: hold++; break;
            }
        }
        return new FlightPlaceCounts(flying, review, gate, layover, circling, hold);
    }

    /// <summary>The count as words, zero counts left out; empty when every count is zero.</summary>
    public string Text() => string.Join(" · ", new (FlightPlace Place, int Count)[]
        {
            (FlightPlace.Flying, Flying), (FlightPlace.InReview, InReview), (FlightPlace.AtTheGate, AtTheGate),
            (FlightPlace.Layover, Layover), (FlightPlace.Circling, Circling), (FlightPlace.OnHold, OnHold),
        }.Where(x => x.Count > 0).Select(x => $"{x.Count} {FlightPlaces.CountWord(x.Place)}"));
}

/// <summary>Reads a <see cref="FlightPlace"/> off a flight and its legs, and says it in the owner's words.</summary>
public static class FlightPlaces
{
    /// <summary>
    /// The flight's place. First match wins: Landed (Moved when <see cref="FlightRow.MovedTo"/> is set), OnHold (the owner's hold), Flying (a leg
    /// flies), InReview (its review runs), else by its legs: none flown is AtTheGate, all done is Circling, otherwise Layover. A leg is flown
    /// when it is Done or Failed or has go-arounds or a start; a Failed leg is still to fly. A go-around held by admission leaves its leg Done and
    /// puts the wait on the flight: all legs Done with <see cref="FlightRow.Queued"/> set and a review kept is a waiting go-around, so Layover.
    /// <paramref name="legs"/> may hold other flights' legs.
    /// </summary>
    public static FlightPlace Of(FlightRow flight, IEnumerable<LegRow> legs)
    {
        if (flight.State == FlightState.Landed)
        {
            return flight.MovedTo is not null ? FlightPlace.Moved : FlightPlace.Landed;
        }
        if (flight.OnHold is not null)
        {
            return FlightPlace.OnHold;
        }
        var own = Own(flight, legs);
        if (own.Any(l => l.State == LegState.Flying))
        {
            return FlightPlace.Flying;
        }
        if (flight.Review?.State == ReviewState.Reviewing)
        {
            return FlightPlace.InReview;
        }
        if (own.Count > 0 && own.All(l => l.State == LegState.Done) && flight.Queued is not null && flight.Review is not null)
        {
            return FlightPlace.Layover;
        }
        var flown = own.Count(Flown);
        if (flown == 0)
        {
            return FlightPlace.AtTheGate;
        }
        return own.Any(l => l.State != LegState.Done) ? FlightPlace.Layover : FlightPlace.Circling;
    }

    private static bool Flown(LegRow leg) => leg.State is LegState.Done or LegState.Failed || leg.GoArounds > 0 || leg.StartedAt is not null;

    private static List<LegRow> Own(FlightRow flight, IEnumerable<LegRow> legs) => [.. legs.Where(l => l.Flight == flight.Code).OrderBy(l => l.Order)];

    /// <summary>The place's word in sentence case.</summary>
    public static string Word(FlightPlace place) => place switch
    {
        FlightPlace.Flying => "Flying",
        FlightPlace.InReview => "In review",
        FlightPlace.AtTheGate => "At the gate",
        FlightPlace.Layover => "Layover",
        FlightPlace.Circling => "Circling",
        FlightPlace.OnHold => "On hold",
        FlightPlace.Landed => "Landed",
        _ => "Moved",
    };

    /// <summary>The place's word in lower case, for use inside a sentence: <c>flying</c>, <c>on hold</c>, <c>landed</c>, <c>moved</c> read as they did.</summary>
    public static string Lower(FlightPlace place) => Word(place).ToLowerInvariant();

    /// <summary>The place's word as a count says it: <c>3 at the gate</c>, <c>1 on layover</c>, <c>1 circling</c>.</summary>
    public static string CountWord(FlightPlace place) => place == FlightPlace.Layover ? "on layover" : Lower(place);

    /// <summary>One sentence on what the place means.</summary>
    public static string Tooltip(FlightPlace place) => place switch
    {
        FlightPlace.Flying => "A worker is flying one of its legs now.",
        FlightPlace.InReview => "Its review is running.",
        FlightPlace.AtTheGate => "No leg has flown yet: it waits to take off.",
        FlightPlace.Layover => "Some legs have flown and the next one is still to fly.",
        FlightPlace.Circling => "Every leg is done and it waits for its PR, its review or its merge.",
        FlightPlace.OnHold => "The owner holds it: nothing starts for it until the release.",
        FlightPlace.Landed => "Its work is in.",
        _ => "It was handed to another node, which flies it now.",
    };

    /// <summary>
    /// The line after the place's word. <paramref name="capCard"/> is the open CI-cap card's id (<see cref="FlightWaiting.CapCardOf"/>) and
    /// <paramref name="planning"/> says a planner is working on a flight with no legs yet. Times are shown in <paramref name="zone"/>, with the date when
    /// not today. Every free text has its brackets turned into commas, so a header's one pair of brackets is never nested.
    /// </summary>
    public static FlightPlaceLine Describe(FlightRow flight, IEnumerable<LegRow> legs, TimeZoneInfo zone, DateTimeOffset now, string? capCard = null, bool planning = false, IReadOnlyCollection<FlightRow>? known = null)
    {
        var place = Of(flight, legs);
        var own = Own(flight, legs);
        string? next = null, waits = null, whole = null;
        DateTimeOffset? since = null;
        DateTimeOffset? askedAt = null;
        switch (place)
        {
            case FlightPlace.Moved:
                waits = flight.MovedTo?.Text;
                since = flight.MovedTo?.At;
                break;
            case FlightPlace.Landed:
                break;
            case FlightPlace.OnHold:
                waits = flight.OnHold is { } hold ? $"by {hold.By}: {hold.Reason}" : null;
                if (waits is not null && PendingRound.Of(own) is { } afterHold)
                {
                    waits = $"{waits}; {PendingRound.Says(afterHold, "after the release")}";
                }
                since = flight.OnHold?.Since;
                break;
            default:
                var nextLeg = NextLeg(flight, own, place);
                next = Next(flight, own, place, nextLeg);
                (waits, whole) = Waits(flight, own, place, nextLeg, capCard, planning, known, legs);
                since = Since(flight, own, place);
                if (whole is not null)
                {
                    askedAt = FlightPhases.QueuedAtOf(flight, own);
                }
                break;
        }
        var lastAsked = askedAt is { } at && now - at > FlightPhases.QueuedRefresh * 2 ? $"last asked {Time(at, zone, now)}" : null;
        return new FlightPlaceLine
        {
            Place = place,
            Next = next is null ? null : AdmissionReasons.Unbracket(next),
            WaitsFor = waits is null ? null : AdmissionReasons.Unbracket(waits),
            Since = since is { } s ? Time(s, zone, now) : null,
            LastAsked = lastAsked,
            WholeReason = whole,
        };
    }

    /// <summary>
    /// The flight's state words for a status line, in the form for use inside brackets (#1891): the owner's hold as its own words with
    /// its brackets as commas (<see cref="AdmissionReasons.Unbracket"/>: a label's hold comment and an owner's reason may hold some), a landed flight as
    /// <c>landed</c> (or where it moved), any other as <see cref="FlightPlaceLine.Bracketed"/>. The planner fact is read from <paramref name="sessions"/>
    /// (a live planner session of the flight), the CI-cap card from <paramref name="cards"/>. The one place <c>pilot status</c>, its Markdown and the
    /// watchtower's briefs get a flight's words from.
    /// </summary>
    public static string StateWords(FlightRow flight, IEnumerable<LegRow> legs, IEnumerable<SessionRow> sessions, IEnumerable<CardRow> cards, TimeZoneInfo zone, DateTimeOffset now, IReadOnlyCollection<FlightRow>? known = null)
    {
        if (flight.State == FlightState.Landed)
        {
            return flight.MovedTo?.Text ?? "landed";
        }
        if (FlightWaiting.OnHoldText(flight) is { } onHold)
        {
            return AdmissionReasons.Unbracket(onHold);
        }
        var planning = sessions.Any(s => s.Flight == flight.Code && s.Role == SessionRole.Planner && s.State is not (SessionState.Ended or SessionState.Failed));
        return Describe(flight, legs, zone, now, FlightWaiting.CapCardOf(flight, cards), planning, known).Bracketed();
    }

    private static string Time(DateTimeOffset at, TimeZoneInfo zone, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return local.ToString(local.Date == TimeZoneInfo.ConvertTime(now, zone).Date ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    // The leg that is next: the first not done, or the last leg for a go-around admission holds (its leg stays Done).
    private static LegRow? NextLeg(FlightRow flight, List<LegRow> own, FlightPlace place) =>
        place is FlightPlace.AtTheGate or FlightPlace.Layover
            ? own.FirstOrDefault(l => l.State != LegState.Done) ?? own.LastOrDefault()
            : null;

    private static string? Next(FlightRow flight, List<LegRow> own, FlightPlace place, LegRow? nextLeg)
    {
        switch (place)
        {
            case FlightPlace.AtTheGate:
            case FlightPlace.Layover:
                // A leg with a waiting go-around is named by what waits (#1993), not a second time as next.
                return nextLeg?.PendingRound is not null ? null : nextLeg?.Name ?? "its plan";
            case FlightPlace.Circling:
                return flight.PullRequest is null && flight.PullRequestUrl is null ? "its PR"
                    : flight.Review is null ? "its review"
                    : flight.Review.State == ReviewState.Passed ? "its merge"
                    : "its review";
            default:
                return null;
        }
    }

    private static (string? Waits, string? Whole) Waits(FlightRow flight, List<LegRow> own, FlightPlace place, LegRow? nextLeg, string? capCard, bool planning, IReadOnlyCollection<FlightRow>? known, IEnumerable<LegRow> legs)
    {
        if (flight.Ci?.CappedWhy is { } capped)
        {
            return ($"stopped: CI ({capped}){(capCard is null ? "" : $", card {capCard}")}: pushes wait for your answer", null);
        }
        // The next step or the review start found GitHub unreachable (#1934): a wait of its own that the sweep ends by asking again, said before a holding pattern's words.
        if (flight.GitHubAwaySince is not null && place is not (FlightPlace.Flying or FlightPlace.InReview))
        {
            return (GitHubAwayWords, null);
        }
        // A push waits for room in the fleet's CI share (PIL987): said in the keeper's words (the node adds since when once it has waited an hour).
        if (flight.CiWaitSince is not null && flight.CiWaitWhy is { Length: > 0 } ciWhy && place is not (FlightPlace.Flying or FlightPlace.InReview))
        {
            return ($"{CiWaitsWords}{ciWhy}", null);
        }
        if (flight.Holding is { } holding)
        {
            return ($"holding: {holding.Reason}", null);
        }
        if (flight.InvestigatorHold is { Length: > 0 } looking)
        {
            return ($"held: an investigator is looking at {looking}", null);
        }
        if (place is FlightPlace.Flying or FlightPlace.InReview)
        {
            return (MergeWait(flight), null);
        }
        // #1993: a go-around accepted and not started yet is what the flight waits for, never a failed leg.
        if (PendingRound.Of(own) is { } round)
        {
            if (flight.State == FlightState.Held)
            {
                return (PendingRound.Says(round, HeldText(flight, known, legs)), null);
            }
            var queued = FlightPhases.QueuedWhy(flight, own);
            return (PendingRound.Says(round, queued is null ? null : AdmissionReasons.Short(queued)), queued is null ? null : PendingRound.Says(round, queued));
        }
        if (flight.State == FlightState.Held)
        {
            return (HeldText(flight, known, legs), null);
        }
        if (nextLeg?.Hold is { } packageHold)
        {
            return ($"holding: {packageHold.Id} {packageHold.Wanted ?? packageHold.Line} not on nuget.org yet", null);
        }
        // #1929: a planner's question (or its nothing-to-plan report) parks the flight until the person answers; the line says so, so a
        // dismissed card does not leave the flight waiting with nothing that names why.
        if (own.Count == 0 && FlightWaiting.PlannerAsksText(flight) is { } asks)
        {
            return (asks, null);
        }
        if (FlightPhases.QueuedWhy(flight, own) is { } why)
        {
            return (AdmissionReasons.Short(why), why);
        }
        if (planning && own.Count == 0)
        {
            return ("a planner is working", null);
        }
        if (own.FirstOrDefault(l => l.State == LegState.Failed) is { } failed)
        {
            return ($"leg {failed.Name} failed", null);
        }
        return (MergeWait(flight), null);
    }

    /// <summary>What a flight's line says while its next step waits for GitHub to be reachable (<see cref="FlightRow.GitHubAwaySince"/>); the node's own constant is this one.</summary>
    public const string GitHubAwayWords = "waiting for GitHub to be reachable";

    /// <summary>What a flight's line starts with while a push waits for room in the fleet's CI share (<see cref="FlightRow.CiWaitWhy"/> follows).</summary>
    public const string CiWaitsWords = "waits for CI: ";

    private static string? MergeWait(FlightRow flight) =>
        flight.Review?.LabelOverride is { } over && over.Contains("conflict", StringComparison.OrdinalIgnoreCase) ? "its PR conflicts with its base"
        : flight.MergeWhenGreen is not null ? "waiting for its checks to pass, then the merge"
        : flight.MergeQueue is { Length: > 0 } queue ? queue
        : null;

    /// <summary>What a flight in the Held state waits for: <c>waiting for PIL5 to land</c>, a flight of another node, or a package.</summary>
    private static string HeldText(FlightRow flight, IReadOnlyCollection<FlightRow>? known, IEnumerable<LegRow> legs)
    {
        var parts = flight.Connections.Where(c => !flight.PackageWaits.Any(w => w.Producer == c)).Select(c => $"{c} to land")
            .Concat(flight.PeerConnections.Select(p => $"{FlightWaiting.Text(p)} to land"))
            .Concat(flight.PackageWaits.Select(FlightWaiting.Text).Distinct(StringComparer.Ordinal))
            .ToArray();
        if (parts.Length == 0)
        {
            return "waiting for a connected flight";
        }
        var text = $"waiting for {string.Join(", ", parts)}";
        var stopped = known is null ? [] : flight.Connections.Select(c => StoppedText(known.FirstOrDefault(f => f.Code == c), legs)).OfType<string>().ToArray();
        return stopped.Length == 0 ? text : $"{text}; {string.Join("; ", stopped)}";
    }

    /// <summary>Why a flight waited for does not move: <c>PIL5 is on hold</c>, or <c>PIL5: leg parser failed</c> with no leg flying; null when it moves or is not known.</summary>
    private static string? StoppedText(FlightRow? other, IEnumerable<LegRow> legs)
    {
        if (other is null || other.State == FlightState.Landed)
        {
            return null;
        }
        if (other.OnHold is not null)
        {
            return $"{other.Code} is on hold";
        }
        var own = Own(other, legs);
        if (PendingRound.Of(own) is { } round && !own.Any(l => l.State == LegState.Flying))
        {
            return $"{other.Code}: {PendingRound.Says(round, null)}";
        }
        return !own.Any(l => l.State == LegState.Flying) && own.FirstOrDefault(l => l.State == LegState.Failed) is { } failed
            ? $"{other.Code}: leg {AdmissionReasons.Unbracket(failed.Name)} failed"
            : null;
    }

    // Since when: the flight's own wait, else by place: a layover's last finished leg, circling's holding, review or last leg, the gate's release or creation.
    private static DateTimeOffset? Since(FlightRow flight, List<LegRow> own, FlightPlace place)
    {
        if (flight.CiWaitSince is { } ciWaiting && flight.CiWaitWhy is { Length: > 0 } && flight.Ci?.CappedWhy is null && place is not (FlightPlace.Flying or FlightPlace.InReview))
        {
            return ciWaiting;
        }
        if (flight.GitHubAwaySince is { } away && flight.Ci?.CappedWhy is null && place is not (FlightPlace.Flying or FlightPlace.InReview))
        {
            return away;
        }
        if (flight.Queued is not null && flight.QueuedSince is { } queued)
        {
            return queued;
        }
        var lastFinished = own.Where(l => l.FinishedAt is not null).OrderBy(l => l.FinishedAt).Select(l => l.FinishedAt).LastOrDefault();
        return place switch
        {
            FlightPlace.Layover => lastFinished ?? flight.ReleasedAt ?? flight.CreatedAt,
            FlightPlace.Circling => flight.Holding?.Since ?? flight.Review?.FinishedAt ?? lastFinished,
            FlightPlace.AtTheGate => flight.ReleasedAt ?? flight.CreatedAt,
            FlightPlace.InReview => flight.Review?.StartedAt,
            FlightPlace.Flying => own.Where(l => l.State == LegState.Flying).Select(l => l.StartedAt).FirstOrDefault(),
            _ => null,
        };
    }
}
