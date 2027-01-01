using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>One follow-up a failed leg's flight waits for: the flight made for it and its state in words (pilot #1718).</summary>
internal sealed record WaitItem(string Code, string? Node, string State, bool Landed, bool Known)
{
    /// <summary><c>DIR386 (landed)</c>, or <c>PIL1715 (flying on DE1)</c>: the code, then the state in words, so colour never carries it.</summary>
    public string Text => $"{Code} ({State})";
}

/// <summary>
/// The "Waits for" line of a leg (pilot #1718 gap 3): <c>DIR386 (landed) -> PIL1715 (flying): retries when all have landed</c>, or
/// <c>... (landed): retrying</c> once every follow-up landed and the node sent the leg round. Built once here from the flight row's <see cref="FlightRow.RepoFollowUps"/> and the
/// snapshot's flights, so the view does no second lookup.
/// </summary>
internal sealed record LegWaitsFor(IReadOnlyList<WaitItem> Items, bool Retrying, bool Restarted = false)
{
    public const string Separator = "->";

    public string Tail => Restarted ? "retrying" : Retrying ? "all landed: the node retries it shortly" : "retries when all have landed";

    public string Text => string.Join($" {Separator} ", Items.Select(i => i.Text)) + ": " + Tail;

    /// <summary>The line for <paramref name="leg"/>, or null when it is not failed (or planned again after a restart) or its flight has no --package or chained follow-up.</summary>
    public static LegWaitsFor? Of(LegRow leg, FlightRow flight, IReadOnlyList<FlightLine> flights)
    {
        // The node's own predicate (FollowUpWait, shared with its sweep): a leg it would not send round shows no line.
        var restarted = FollowUpWait.Restarted(flight, leg);
        if (!restarted && !FollowUpWait.Waiting(flight, leg))
        {
            return null;
        }
        // Every --package row is named, one without a flight yet too: it is what the leg still waits for, though the sweep reads only those with a flight.
        var items = flight.RepoFollowUps.Where(u => u is { Package: true, NoFlight: null }).Select(w => ItemOf(w, flights)).ToList();
        return new LegWaitsFor(items, items.All(i => i.Landed), restarted);
    }

    private static WaitItem ItemOf(CrossRepoFollowUp w, IReadOnlyList<FlightLine> flights)
    {
        if (w.Flight is not { Length: > 0 } code)
        {
            return new WaitItem($"{w.Repo}#{w.Issue}", null, "no flight yet", false, false);
        }
        var known = flights.FirstOrDefault(f => f.Code == code);
        var landed = w.Landed is not null || known?.Row.State == FlightState.Landed;
        // A row of this node's own records its machine name, so the node is named only for a flight the snapshot shows on another node, or one it does not show.
        var node = known is not null ? known.Node?.Name : w.Node is { Length: > 0 } n ? n : null;
        var state = landed ? "landed" : known is not null ? known.State.ToLowerInvariant() : node is not null ? "on " + node : "no flight yet";
        if (!landed && known is not null && node is not null)
        {
            state += " on " + node;
        }
        return new WaitItem(code, node, state, landed, known is not null);
    }
}
