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
/// <c>... (landed): retrying</c> once every follow-up landed. Built once here from the flight row's <see cref="FlightRow.RepoFollowUps"/> and the
/// snapshot's flights, so the view does no second lookup.
/// </summary>
internal sealed record LegWaitsFor(IReadOnlyList<WaitItem> Items, bool Retrying)
{
    public const string Separator = "->";

    public string Tail => Retrying ? "retrying" : "retries when all have landed";

    public string Text => string.Join($" {Separator} ", Items.Select(i => i.Text)) + ": " + Tail;

    /// <summary>The line for <paramref name="leg"/>, or null when it is not failed (or planned again after a restart) or its flight has no --package or chained follow-up.</summary>
    public static LegWaitsFor? Of(LegRow leg, FlightRow flight, IReadOnlyList<FlightLine> flights)
    {
        var waits = flight.RepoFollowUps.Where(f => f.Package).ToList();
        if (waits.Count == 0)
        {
            return null;
        }
        var items = waits.Select(w => ItemOf(w, flights)).ToList();
        var allLanded = items.All(i => i.Landed);
        var restarted = leg.State is LegState.Planned or LegState.Flying && leg.GoArounds > 0 && allLanded && waits.Any(w => w.Resumed is not null);
        if (leg.State != LegState.Failed && !restarted)
        {
            return null;
        }
        return new LegWaitsFor(items, allLanded);
    }

    private static WaitItem ItemOf(CrossRepoFollowUp w, IReadOnlyList<FlightLine> flights)
    {
        if (w.Flight is not { Length: > 0 } code)
        {
            return new WaitItem($"{w.Repo}#{w.Issue}", null, "no flight yet", false, false);
        }
        var known = flights.FirstOrDefault(f => f.Code == code);
        var landed = w.Landed is not null || known?.Row.State == FlightState.Landed;
        var node = w.Node is { Length: > 0 } n ? n : null;
        var state = landed ? "landed" : known is not null ? known.State : node is not null ? "on " + node : "no flight yet";
        if (!landed && known is not null && node is not null)
        {
            state += " on " + node;
        }
        return new WaitItem(code, node, state, landed, known is not null);
    }
}
