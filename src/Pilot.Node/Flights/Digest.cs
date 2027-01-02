using System.Globalization;
using System.Text;
using Pilot.Contracts;
using Pilot.Node.Updates;

namespace Pilot.Node.Flights;

/// <summary>
/// The digest, at 08:00 and 18:00 local time: one For-you card summing up what happened since the last one (what landed,
/// what the node and the watchtower handled, line by line, never as a count) and what is parked (held flights, failed
/// legs, open cards). It replaces the last digest if that is still open, and reaches the watchtower like any card, which
/// pushes it to the controller.
/// </summary>
public sealed class Digest(NodeState state, TimeProvider time) : BackgroundService
{
    public const string Kind = "digest";

    /// <summary>The local times of day it is raised at.</summary>
    public IReadOnlyList<TimeOnly> At { get; init; } = [new TimeOnly(8, 0), new TimeOnly(18, 0)];

    /// <summary>How many handled lines a digest lists before it says how many more there were (15 until #713 asked for a shorter list).</summary>
    public int MaxLines { get; init; } = 8;

    /// <summary>The bounds past which work is stale (#736); the defaults unless the node wires its settings.</summary>
    public Func<StaleBounds> Bounds { get; set; } = () => new StaleBounds();

    /// <summary>Whether the autopilot switch is on (PIL1285); the Autopilot part is only written then. Off unless the node wires its settings.</summary>
    public Func<bool> Autopilot { get; set; } = () => false;

    /// <summary>The token ledger the investigator's spend is read from; null leaves the spend line out.</summary>
    public Sessions.SpendLedger? Ledger { get; set; }

    // A digest card's cause: the moment it was composed at. Its own for every digest, so no dismissal holds back the next one (#2236).
    private const string CauseLead = "digest:";

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        var checkedAt = time.GetUtcNow();
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), time, stopping);
                var now = time.GetUtcNow();
                if (Due(checkedAt, now))
                {
                    Raise(now);
                }
                checkedAt = now;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>Whether a digest time of day falls in (<paramref name="from"/>, <paramref name="to"/>], in local time.</summary>
    public bool Due(DateTimeOffset from, DateTimeOffset to)
    {
        var zone = time.LocalTimeZone;
        var start = TimeZoneInfo.ConvertTime(from, zone);
        var end = TimeZoneInfo.ConvertTime(to, zone);
        for (var day = DateOnly.FromDateTime(start.DateTime); day <= DateOnly.FromDateTime(end.DateTime); day = day.AddDays(1))
        {
            foreach (var at in At)
            {
                var moment = new DateTimeOffset(day.ToDateTime(at), zone.GetUtcOffset(day.ToDateTime(at)));
                if (moment > start && moment <= end)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Raises the digest of what happened since the last digest card in the store (or the last 12 hours with none), closing an earlier one
    /// still open. Always a card of its own: its cause is <paramref name="now"/>, so a dismissed digest with the same title holds nothing back.
    /// </summary>
    public CardRow Raise(DateTimeOffset now)
    {
        var (title, detail) = Compose(WindowStart(state.CardsForAll(), now), now);
        state.CloseCardsAbout(Verbs.NodeTarget, "a newer digest", Kind);
        var card = state.RaiseCard(CardBin.ForYou, Kind, Verbs.NodeTarget, title, detail,
            [new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" }],
            cause: $"{CauseLead}{now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)}");
        return card;
    }

    // The moment a digest's window ends, which the next one starts at: the one it was composed at, not the card's own time, which is later.
    // A digest raised before #2236 has its title as cause, so its card time.
    private static DateTimeOffset EdgeOf(CardRow digest) =>
        digest.Cause is { } cause && cause.StartsWith(CauseLead, StringComparison.Ordinal)
        && DateTimeOffset.TryParseExact(cause[CauseLead.Length..], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : digest.At;

    // Where the window ending at end starts: the edge of the newest earlier digest card, open or closed, else 12 hours back. Read from the
    // store, so a restart keeps it.
    private static DateTimeOffset WindowStart(IEnumerable<CardRow> cards, DateTimeOffset end, string? except = null) =>
        cards.Where(c => c.Kind == Kind && c.Id != except).Select(EdgeOf).Where(edge => edge <= end)
            .Select(edge => (DateTimeOffset?)edge).Max() ?? end - TimeSpan.FromHours(12);

    /// <summary>
    /// The Handled kinds a digest never counts as news (#1701). Each is a line the node writes about its own routine, so a digest whose only
    /// Handled lines are these has nothing new: the investigator's own lines (an outcome it already decided, its start, a join, a gate, an
    /// allowance), a peer going away and coming back, an idle-maintenance run and an archive-sweep summary. <see cref="FlightArchiveSweep.HeldKind"/>
    /// is not here: it is said once per flight and reason, so it is news. A successful self-update is routine too (#2211), though its title holds two
    /// version numbers: the set only filters the Handled bin, so a failed update (a For-you or Ring card) stays news as an open card. The branch
    /// sweep's kind is not here, since only its quiet lines are routine (<see cref="LandedBranchSweep.IsQuietLine"/>). A disk sweep (its title
    /// holds the size freed), a fresh watchtower and its wait to start are routine too (#2236); a low disk, a failed start and anything that
    /// rings are open cards, so still news. A 5-hour usage line is routine (#2307): its title holds the percent, so every percent of a window that
    /// runs high read as news, and there is nothing to do about one (the node holds starts and resumes the workers once the window resets).
    /// </summary>
    public static IReadOnlySet<string> RoutineHandledKinds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Investigator.HandledKind, Investigator.StartKind, Investigator.JoinKind, Investigator.GateKind, Investigator.AllowanceKind,
        PeerAway.Kind, PeerAway.Returned, IdleMaintenance.Kind, FlightArchiveSweep.SummaryKind,
        NodeUpdater.Kind,
        DiskSweep.Kind, Watchtower.Started, Watchtower.Waits,
        Sessions.UsageReader.HighKind,
    };

    // The words StaleSection.Line writes after the subject; keep in step with it.
    private static readonly string[] StaleWords = ["held on an unreachable node", "rechecking", "stale", "ringing", "holding", "open"];

    /// <summary>
    /// The keys of what a digest card lists as news (#1701), each by what it is about and never by a part that moves by itself (an age, a count):
    /// <c>handled:title</c>, <c>landed:CODE</c>, <c>hold:CODE</c>, <c>held:CODE</c>, <c>failed:flight/leg</c>, <c>card:id</c>, <c>follow-up:line</c>
    /// and <c>stale:subject, word</c>. Handled items come from the store (the window <see cref="Raise"/> gave <see cref="Compose"/>), so the
    /// MaxLines cap never hides one; the rest are read from the detail. The Autopilot part is never read.
    /// </summary>
    public static IReadOnlyList<string> NewsItems(NodeState state, CardRow digest)
    {
        var cards = state.CardsForAll();
        var end = EdgeOf(digest);
        var since = WindowStart(cards, end, digest.Id);
        var keys = new List<string>();
        // An investigator's own goal-verb run is raised as a NodeRan card asked by it: the Handled twin of its Did line, a decision already made.
        foreach (var card in cards.Where(c => c.Bin == CardBin.Handled && c.Held is null && c.At > since && c.At <= end && !RoutineHandledKinds.Contains(c.Kind)
            && !(c.Kind == LandedBranchSweep.SummaryKind && LandedBranchSweep.IsQuietLine(c.Title))
            && !(c.Kind == CardKinds.NodeRan && Sessions.SessionRoles.IsInvestigatorName(c.AskedBy))).OrderBy(c => c.At))
        {
            AddOnce(keys, $"handled:{card.Title}");
        }
        foreach (var key in ReadDetail(digest.Detail ?? ""))
        {
            AddOnce(keys, key);
        }
        return keys;
    }

    private static void AddOnce(List<string> keys, string key)
    {
        if (!keys.Contains(key, StringComparer.Ordinal))
        {
            keys.Add(key);
        }
    }

    // Reads the stale, Landed and Parked lines Compose writes; keep the two in step (as Investigator.KeyOfStartTitle is with Begin). A line at
    // column 0 opens a section; the Handled and Autopilot parts are never read, and the Autopilot part's own lines are indented.
    private static IEnumerable<string> ReadDetail(string detail)
    {
        var section = "";
        foreach (var raw in detail.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("- ", StringComparison.Ordinal))
            {
                if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
                {
                    section = line.StartsWith($"{StaleSection.Heading}:", StringComparison.Ordinal) ? "stale"
                        : line.StartsWith("Landed:", StringComparison.Ordinal) ? "landed"
                        : line.StartsWith("Parked:", StringComparison.Ordinal) ? "parked" : "other";
                }
                continue;
            }
            var body = line[2..];
            if (section == "stale")
            {
                // The subject is the text up to the first ", "; the word follows it (a quoted summary later in the line cannot take its place).
                var comma = body.IndexOf(", ", StringComparison.Ordinal);
                if (comma > 0)
                {
                    var rest = body[(comma + 2)..];
                    // A stale leg's line reads "stale, flown 7 h", so a comma ends its word as a space ends the others.
                    var word = StaleWords.FirstOrDefault(w => rest.StartsWith($"{w} ", StringComparison.Ordinal) || rest.StartsWith($"{w},", StringComparison.Ordinal));
                    if (word is not null)
                    {
                        yield return $"stale:{body[..comma]}, {word}";
                    }
                }
            }
            else if (section == "landed")
            {
                var colon = body.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    yield return $"landed:{body[..colon]}";
                }
            }
            else if (section == "parked" && ParkedKey(body) is { } key)
            {
                yield return key;
            }
        }
    }

    private static string? ParkedKey(string body)
    {
        var space = body.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0)
        {
            return null;
        }
        var first = body[..space];
        var rest = body[(space + 1)..];
        if (first == "follow-ups")
        {
            // Keyed by the repo only: a count (N open) or the without-a-flight list shrinking is no news.
            var colon = rest.IndexOf(':', StringComparison.Ordinal);
            return colon > 0 ? $"follow-up:{rest[..colon].Trim()}" : null;
        }
        if (first.Contains('/', StringComparison.Ordinal) && rest.StartsWith("failed:", StringComparison.Ordinal))
        {
            return $"failed:{first}";
        }
        if (rest.StartsWith("open: ", StringComparison.Ordinal))
        {
            return $"card:{first}";
        }
        // A held flight says its place and what it waits for ("At the gate, waiting for PIL7 to land"); a flight on the owner's hold says "on hold by ...".
        return !rest.StartsWith("on hold", StringComparison.Ordinal) && rest.Contains("waiting for", StringComparison.Ordinal) ? $"held:{first}" : $"hold:{first}";
    }

    /// <summary>The digest's title and lines for (<paramref name="since"/>, <paramref name="now"/>].</summary>
    public (string Title, string Detail) Compose(DateTimeOffset since, DateTimeOffset now)
    {
        var flights = state.Flights();
        // A flight that landed since the last digest is listed whether or not it was archived since: its light row says the same.
        var landed = flights.SelectMany(f => f.LandedAt is { } at && at > since && at <= now ? new[] { (f.Code, Title: f.Title ?? f.Item.Noun, Url: f.PullRequestUrl, At: at) } : [])
            .Concat(state.ArchivedFlightRows().SelectMany(a => a.LandedAt is { } at && at > since && at <= now ? new[] { (a.Code, Title: a.Title ?? $"issue #{a.Issue}", Url: a.PullRequestUrl, At: at) } : []))
            .OrderBy(f => f.At).ToList();
        var cards = state.CardsForAll();
        var handled = cards.Where(c => c.Bin == CardBin.Handled && c.Held is null && c.At > since && c.At <= now).OrderBy(c => c.At).ToList();
        var open = cards.Where(c => c.State == CardState.Open && c.Held is null && c.Kind != Kind).ToList();
        var onHold = flights.Where(f => f.State != FlightState.Landed && f.OnHold is not null).ToList();
        var held = flights.Where(f => f.State == FlightState.Held && f.OnHold is null).ToList();
        // A failed leg of a flight that landed or is gone is no work left, and one whose cards were all answered or dismissed is the person's
        // already: neither is a parked line (#713).
        var inPlay = flights.Where(f => f.State != FlightState.Landed).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        bool Settled(LegRow leg) => cards.Where(c => c.Subject == Verbs.LegTarget(leg.Flight, leg.Name)).ToList() is { Count: > 0 } about && about.All(c => c.State != CardState.Open);
        var failed = state.Legs().Where(l => l.State == LegState.Failed && inPlay.Contains(l.Flight) && !Settled(l)).ToList();
        var places = FlightPlaceCounts.Of(flights, state.Legs()).Text();

        var stale = StaleSection.Read(state, now, Bounds(), time.LocalTimeZone);
        var title = $"Digest: {Count(landed.Count, "landed", "landed")}, {(places.Length == 0 ? "nothing in the air" : places)}, {Count(open.Count, "card open", "cards open")}{(stale.Count > 0 ? $", {stale.Count} gone stale" : "")}";
        var text = new StringBuilder();
        foreach (var line in StaleSection.Lines(stale, flights))
        {
            text.AppendLine(line);
        }
        text.AppendLine(landed.Count == 0 ? "Landed: none." : "Landed:");
        foreach (var flight in landed)
        {
            text.AppendLine($"- {flight.Code}: {flight.Title}{(flight.Url is { } url ? $" ({url})" : "")}");
        }
        text.AppendLine(handled.Count == 0 ? "Handled: nothing." : "Handled:");
        // The same line again (a planner started afresh, a merge queued) is one line with its count: the list says what happened, not how often (#713).
        // A 5-hour usage line holds its percent in its title, so one window read high would be a line per percent: its cards are one line by the
        // reset in their cause, with the highest figure the window had (#2307). A usage card from before the cause is listed by its title.
        var groups = handled.GroupBy(c => (Window: UsageWindowOf(c), Title: UsageWindowOf(c) is null ? c.Title : null)).ToList();
        foreach (var group in groups.Take(MaxLines))
        {
            if (group.Key.Window is { } window)
            {
                var highest = cards.Max(c => c.Bin == CardBin.Handled && UsageWindowOf(c) == window
                    && Sessions.UsageReader.TryReadHighCause(c.Cause, out _, out var percent) ? percent : 0);
                var ends = TimeZoneInfo.ConvertTime(window, time.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture);
                text.AppendLine($"- 5-hour usage reached {highest}% in the window ending {ends}");
                continue;
            }
            text.AppendLine(group.Count() == 1 ? $"- {group.Key.Title}" : $"- {group.Key.Title} ({group.Count()} times)");
        }
        if (groups.Skip(MaxLines).Sum(g => g.Count()) is var rest and > 0)
        {
            text.AppendLine($"- and {rest} more (pilot cards --all)");
        }
        foreach (var line in AutopilotLines(since, now, cards))
        {
            text.AppendLine(line);
        }
        var followUps = state.FollowUps()?.Lines().ToList() ?? [];
        if (onHold.Count + held.Count + failed.Count + open.Count + followUps.Count > 0)
        {
            text.AppendLine("Parked:");
            foreach (var flight in onHold)
            {
                text.AppendLine($"- {flight.Code} {FlightWaiting.OnHoldText(flight)}");
            }
            foreach (var flight in held)
            {
                text.AppendLine($"- {flight.Code} {FlightPlaces.StateWords(flight, state.Legs(), [], cards, TimeZoneInfo.Local, DateTimeOffset.UtcNow, flights)}");
            }
            foreach (var leg in failed)
            {
                text.AppendLine($"- {leg.Flight}/{leg.Name} failed: {leg.Report?.Split('\n')[0] ?? "no report"}");
            }
            foreach (var card in open)
            {
                text.AppendLine($"- {card.Id} open: {card.Title}");
            }
            foreach (var line in followUps)
            {
                text.AppendLine($"- {line}");
            }
        }
        return (title, text.ToString().TrimEnd());
    }

    /// <summary>
    /// With autopilot on: what the watchtower and the investigators did, what they filed and what they escalated, line by line with each why,
    /// capped like the handled list, and the investigator's spend in the period in one line. Nothing with it off.
    /// </summary>
    private List<string> AutopilotLines(DateTimeOffset since, DateTimeOffset now, IReadOnlyList<CardRow> cards)
    {
        var lines = new List<string>();
        if (!Autopilot())
        {
            return lines;
        }
        var decisions = state.Decisions(since: since).Where(d => d.At <= now && !d.ThisMachineOnly).ToList();
        // A goal verb the watchtower or an investigator ran is recorded by the node's own path (Autopilot.Handled), by the session's name and
        // as the node's rules: it is theirs by who ran it. The sessions' rows (or their names, for a row since gone) say who is who.
        var actors = state.Sessions().Where(s => s.Role is SessionRole.Watchtower or SessionRole.Investigator).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        bool Theirs(DecisionRow d) => d.ByKind is DecisionByKinds.Watchtower or Investigator.By
            || d.ByKind == DecisionByKinds.NodeRules && (actors.Contains(d.By) || Sessions.SessionRoles.IsInvestigatorName(d.By));
        bool Files(DecisionRow d) => d.ByKind == Investigator.By ? d.Choice == Investigator.IssueOutcome
            : d.ByKind == DecisionByKinds.NodeRules && (d.Question.StartsWith($"Run {Verbs.CreateIssue} ", StringComparison.Ordinal) || d.Question.StartsWith($"Run {Verbs.CreateFlight} ", StringComparison.Ordinal));
        var by = decisions.Where(Theirs).ToList();
        var filed = by.Where(Files).ToList();
        var escalated = by.Where(d => d.ByKind == Investigator.By && d.Choice == Investigator.RingOutcome).ToList();
        var did = by.Except(filed).Except(escalated)
            .Select(d => $"{d.Subject}: {DoneOf(d)} ({d.By}), {d.Reason}")
            .Concat(cards.Where(c => c.Kind == CardKinds.RepeatTask && c.At > since && c.At <= now).Select(c => $"{c.Subject}: {c.Title}"))
            .ToList();
        lines.Add("Autopilot:");
        AddList(lines, "Did", did);
        AddList(lines, "Filed", filed.Select(d => $"{d.Subject}: {d.Reason}").ToList());
        AddList(lines, "Escalated", escalated.Select(d => $"{d.Subject}: {d.Reason}").ToList());
        if (Ledger is { } ledger)
        {
            var spent = ledger.Since(since).Where(e => e.Role == "investigator" && e.At > since && e.At <= now).ToList();
            lines.Add(spent.Count == 0
                ? "  Investigator spend: none."
                : $"  Investigator spend: {spent.Sum(e => e.Tokens):N0} tokens in {spent.Select(e => e.Session).Distinct().Count()} runs (the ledger prices no cost).");
        }
        return lines;
    }

    // A goal verb the node ran for a session reads as the verb ("Run go-around flight/PIL5/leg for x?" is go-around), not as "Run it".
    // The reset of the 5-hour window a usage line is about, null for every other card.
    private static DateTimeOffset? UsageWindowOf(CardRow card) =>
        card.Kind == Sessions.UsageReader.HighKind && Sessions.UsageReader.TryReadHighCause(card.Cause, out var reset, out _) ? reset : null;

    private static string DoneOf(DecisionRow d) =>
        d.ByKind == DecisionByKinds.NodeRules && d.Question.StartsWith("Run ", StringComparison.Ordinal) ? d.Question["Run ".Length..].Split(' ')[0] : d.Choice;

    private void AddList(List<string> lines, string name, List<string> items)
    {
        lines.Add(items.Count == 0 ? $"  {name}: nothing." : $"  {name}:");
        lines.AddRange(items.Take(MaxLines).Select(i => $"  - {i}"));
        if (items.Count > MaxLines)
        {
            lines.Add($"  - and {items.Count - MaxLines} more (pilot decisions)");
        }
    }

    private static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
}
