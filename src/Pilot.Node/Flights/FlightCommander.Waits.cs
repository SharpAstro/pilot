using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class FlightCommander
{
    /// <summary><c>flight-priority flight/&lt;code&gt; &lt;level&gt;</c>: writes the issue's Priority field (or clears it with <c>none</c>); refused where the repo has no field.</summary>
    private async Task<string> SetPriorityAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = Find(command.Target);
        var level = ParseLevel(command.Args.FirstOrDefault());
        await WriteLevelAsync(flight, level, cancellationToken);
        return $"{flight.Code} priority {(level is { } l ? IssuePriorities.Name(l) : "cleared")}";
    }

    private static IssuePriority? ParseLevel(string? text)
    {
        var word = text?.Trim();
        if (string.Equals(word, "none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return IssuePriorities.TryParse(word, out var parsed) ? parsed : throw new FlightException("priority is one of urgent, high, medium, low or none");
    }

    /// <summary>Writes <paramref name="level"/> to the flight's issue through its tracker and puts it on the row; the one path <c>flight-priority</c> and <c>flight-order</c> share.</summary>
    private async Task WriteLevelAsync(FlightRow flight, IssuePriority? level, CancellationToken cancellationToken)
    {
        if (Trackers?.Of(flight.Tracker) is not { } tracker)
        {
            throw new FlightException($"{flight.Code} has no tracker to set a priority on");
        }
        var read = await tracker.PriorityAsync(flight.RepoPath, flight.Issue, cancellationToken);
        if (!read.HasField)
        {
            throw new FlightException($"{flight.Code}'s repo has no Priority field (or the token cannot read it); mark a priority flight with the '{IssuePriorities.Label}' label instead");
        }
        await tracker.SetPriorityAsync(flight.RepoPath, flight.Issue, level, cancellationToken);
        state.UpdateFlight(flight.Code, f => f with { HasPriorityField = true, IssuePriority = level, QueuePlace = null });
    }

    /// <summary>
    /// <c>flight-order flight/&lt;code&gt; &lt;level&gt; [before|after &lt;code&gt;]</c> (pilot #260): the flight goes to the level (written as flight-priority writes it when
    /// it differs) and before or after a neighbour of this node at that level, or first in the level with none. Every not-landed flight of the level then
    /// carries its rank, 0 to n-1, and only the flight named (and those named before) is given a place (#2188): the others keep following the rules.
    /// A place the order could not hold, behind a flight that waits for this one or ahead of one it waits for, is refused with nothing written.
    /// </summary>
    private async Task<string> OrderAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = Find(command.Target);
        if (flight.State == FlightState.Landed)
        {
            throw new FlightException($"{flight.Code} has landed, so it has no place in the queue");
        }
        if (command.Args.Length is not (1 or 3))
        {
            throw new FlightException("flight-order takes a level and, optionally, before or after another flight: <level> [before|after <code>]");
        }
        var level = ParseLevel(command.Args[0]);
        var admission = state.Admission();
        var before = false;
        FlightRow? neighbour = null;
        if (command.Args.Length == 3)
        {
            before = command.Args[1].Trim().ToLowerInvariant() switch
            {
                "before" => true,
                "after" => false,
                _ => throw new FlightException($"say before or after, not {command.Args[1]}"),
            };
            var code = command.Args[2].Trim();
            neighbour = state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))
                ?? throw new FlightException($"There is no flight {code} on this node to place {flight.Code} {(before ? "before" : "after")}");
            if (string.Equals(neighbour.Code, flight.Code, StringComparison.OrdinalIgnoreCase))
            {
                throw new FlightException($"{flight.Code} cannot go {(before ? "before" : "after")} itself; name another flight");
            }
            if (neighbour.State == FlightState.Landed)
            {
                throw new FlightException($"{neighbour.Code} has landed, so {flight.Code} cannot go {(before ? "before" : "after")} it; name a flight still waiting");
            }
            var theirs = QueuedFlight.LevelOf(neighbour, admission);
            if (theirs != level)
            {
                throw new FlightException($"{neighbour.Code} is at {LevelText(theirs)}, not {LevelText(level)}; name a flight at {LevelText(level)} or set {flight.Code}'s level to {LevelText(theirs)}");
            }
            var (waiter, waited) = before ? (flight, neighbour) : (neighbour, flight);
            if (QueueOrder.WaitsFor(QueueItems(admission), (Machine, waiter.Code), (Machine, waited.Code)))
            {
                throw new FlightException($"{waiter.Code} waits for {waited.Code}, directly or through others, so {flight.Code} cannot go {(before ? "before" : "after")} {neighbour.Code}");
            }
        }
        if (QueuedFlight.LevelOf(flight, admission) != level)
        {
            await WriteLevelAsync(flight, level, cancellationToken);
        }
        // The level as it is numbered: its own order, before the flights others wait for are brought forward (QueueSpot.Listed). Numbered by
        // the brought-forward positions, a given flight could find the one numbered ahead of it further down the level and follow it there.
        var items = QueueItems(admission);
        var ofLevel = items.Where(i => i.Level == level && i.Code != flight.Code).Select(i => i.Code).ToHashSet(StringComparer.Ordinal);
        var group = QueueOrder.Of(items).Where(s => ofLevel.Contains(s.Code)).OrderBy(s => s.Listed).Select(s => s.Code).ToList();
        var at = neighbour is null ? 0 : group.FindIndex(c => string.Equals(c, neighbour.Code, StringComparison.OrdinalIgnoreCase)) + (before ? 0 : 1);
        group.Insert(at, flight.Code);
        for (var rank = 0; rank < group.Count; rank++)
        {
            var named = group[rank] == flight.Code;
            var place = rank;
            state.UpdateFlight(group[rank], f => f with
            {
                QueuePlace = new QueuePlace(level, place) { Given = named || f.QueuePlace?.Given == true && QueueOrder.LiveRank(f.QueuePlace, level) is not null },
            });
        }
        var made = neighbour is null
            ? $"{flight.Code} now first at {LevelText(level)}{(group.Count > 1 ? $", before {group[1]}" : "")}"
            : $"{flight.Code} now {(before ? "before" : "after")} {neighbour.Code} at {LevelText(level)}";
        // Brought forward by a third flight: it goes earlier than the place asked for.
        var spot = QueueOrder.Of(QueueItems(admission)).First(s => s.Code == flight.Code);
        return spot.ForCode is { } waiting && waiting != neighbour?.Code
            ? $"{made}; it still goes earlier than that, as {waiting} waits for it"
            : made;
    }

    // This node's not-landed flights as the one order takes them.
    private QueueItem[] QueueItems(AdmissionRow? admission) =>
        [.. state.Flights().Where(f => f.State != FlightState.Landed).Select(f =>
        {
            var level = QueuedFlight.LevelOf(f, admission);
            var waits = f.Connections.Select(c => (Machine, c))
                .Concat(f.PeerConnections.Select(c => (c.Node, c.Code)))
                .Concat(f.PackageWaits.Select(w => (Machine, w.Producer)));
            if (f.FoldedInto is { } into)
            {
                waits = waits.Append((Machine, into));
            }
            return new QueueItem(Machine, f.Code, level, QueueOrder.LiveRank(f.QueuePlace, level), f.QueuePlace?.Given == true,
                QueuedFlight.ReviewNext(f, state.Legs(f.Code)), f.CreatedAt, [.. waits]);
        })];

    private static string LevelText(IssuePriority? level) => level is { } l ? IssuePriorities.Name(l) : "no priority";

    private void FlyAnyway(CommandRequest command)
    {
        var flight = Find(command.Target);
        if (flight.State == FlightState.Landed)
        {
            throw new FlightException($"{flight.Code} has landed");
        }
        if (flight.PackageWaits.Length == 0)
        {
            throw new FlightException($"{flight.Code} waits for no package{(flight.State == FlightState.Held ? $", only for {FlightWaiting.For(flight)}" : "")}");
        }
        var dropped = string.Join(", ", flight.PackageWaits.Select(FlightWaiting.Text).Distinct(StringComparer.Ordinal));
        state.PutFlight(Settle(flight with { PackageWaits = [] }));
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), $"{command.Who} let {flight.Code} fly without {dropped}", PackageWatch.LateKind);
    }

    /// <summary>
    /// Drops <paramref name="met"/> (package id and producer code) from the waits of <paramref name="code"/>, as the node found
    /// each package on nuget.org, and lets the flight go once nothing else holds it. One at a time with the flight verbs.
    /// <paramref name="versions"/> is the version that met each wait: it is kept as a <see cref="PackagePin"/>, so the consumer's
    /// next leg bumps its pin to it (PIL802).
    /// </summary>
    public async Task DropPackageWaitsAsync(string code, IReadOnlyCollection<(string Id, string Producer)> met, CancellationToken cancellationToken,
        IReadOnlyDictionary<(string Id, string Producer), string>? versions = null)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { } flight || flight.State == FlightState.Landed)
            {
                return;
            }
            var rest = flight.PackageWaits.Where(w => !met.Contains((w.Id, w.Producer))).ToArray();
            if (rest.Length == flight.PackageWaits.Length)
            {
                return;
            }
            var pins = flight.PackagePins.ToList();
            foreach (var wait in flight.PackageWaits.Where(w => met.Contains((w.Id, w.Producer))))
            {
                if (versions?.TryGetValue((wait.Id, wait.Producer), out var version) == true)
                {
                    pins.RemoveAll(p => string.Equals(p.Id, wait.Id, StringComparison.OrdinalIgnoreCase));
                    pins.Add(new PackagePin { Id = wait.Id, Version = version, Producer = wait.Producer });
                }
            }
            state.PutFlight(Settle(flight with { PackageWaits = rest, PackagePins = [.. pins] }));
            if (rest.Length == 0)
            {
                state.CloseCardsAbout(Verbs.FlightTarget(code), "its package is on nuget.org", PackageWatch.LateKind);
            }
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Marks the wait for <paramref name="id"/> of <paramref name="producer"/> on <paramref name="code"/> as said to be late, so no second card is raised for it.</summary>
    public async Task MarkPackageWaitLateAsync(string code, string id, string producer, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            if (state.Flights().FirstOrDefault(f => f.Code == code) is { } flight)
            {
                state.PutFlight(flight with { PackageWaits = [.. flight.PackageWaits.Select(w => w.Id == id && w.Producer == producer ? w with { Escalated = true } : w)] });
            }
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>A flight held while any flight it connects from (on this node or another) has not landed or any package it waits for is not up, flying otherwise; a landed one stays landed.</summary>
    private FlightRow Settle(FlightRow flight)
    {
        if (flight.State == FlightState.Landed)
        {
            return flight;
        }
        var flights = state.Flights().ToDictionary(f => f.Code, StringComparer.Ordinal);
        // A flight that went to another node is Landed here but has not landed: what waits for it keeps waiting.
        var held = flight.PackageWaits.Length > 0 || flight.PeerConnections.Length > 0 || flight.Connections.Any(c => flights.TryGetValue(c, out var other)
            ? other.State != FlightState.Landed || other.MovedTo is not null
            // Not live: an archived flight is a landed one (unless it moved to another node); any other code is a flight not seen yet.
            : state.ArchivedRow(c) is not { MovedTo: null });
        var state2 = held ? FlightState.Held : FlightState.Flying;
        // PIL1458: the one place a Held flight turns Flying, so the stale clock can count from its release.
        return flight.State == FlightState.Held && state2 == FlightState.Flying
            ? flight with { State = state2, ReleasedAt = time.GetUtcNow() }
            : flight with { State = state2 };
    }

    /// <summary>The flight with each wait for a flight on this very node (a moved flight's waits, or a waited-for flight that moved here) made a wait of its own node's.</summary>
    private FlightRow WaitsHere(FlightRow flight)
    {
        var here = flight.PeerConnections.Where(c => string.Equals(c.Node, Machine, StringComparison.OrdinalIgnoreCase)).ToList();
        return here.Count == 0
            ? flight
            : flight with
            {
                Connections = [.. flight.Connections.Union(here.Select(c => c.Code), StringComparer.Ordinal)],
                PeerConnections = [.. flight.PeerConnections.Except(here)],
            };
    }

    /// <summary>Whether <paramref name="flight"/> waits for <paramref name="code"/>, directly or through the flights it waits for.</summary>
    internal static bool WaitsFor(NodeState state, FlightRow flight, string code)
    {
        var flights = state.Flights().ToDictionary(f => f.Code, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(flight.Connections);
        while (queue.TryDequeue(out var next))
        {
            if (next == code)
            {
                return true;
            }
            if (seen.Add(next) && flights.TryGetValue(next, out var row))
            {
                foreach (var c in row.Connections)
                {
                    queue.Enqueue(c);
                }
            }
        }
        return false;
    }
}
