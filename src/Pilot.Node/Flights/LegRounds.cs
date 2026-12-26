using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Keeps <see cref="LegRow.Rounds"/> (#2172): a pure reading of the row the state holds and the one put over it, used by
/// <see cref="NodeState.PutLeg"/>, the one place every change of a leg passes. It takes no clock of its own and no lock.
/// </summary>
internal static class LegRounds
{
    /// <summary><paramref name="leg"/> as it is to be kept over <paramref name="held"/> (null for a new leg), with its ended rounds.</summary>
    public static LegRow Record(LegRow? held, LegRow leg, DateTimeOffset now)
    {
        if (held is null)
        {
            return leg;
        }
        // The held rows are the record: callers write from copies read earlier. A row holding more is a flight that moved away and came back.
        LegRound[] rounds;
        if (leg.Rounds.Length > held.Rounds.Length)
        {
            rounds = leg.Rounds;
        }
        else if (leg.StartedAt is null && held.StartedAt is not null)
        {
            // Planned again: it starts over, as its go-around count does.
            return leg with { Rounds = [] };
        }
        else
        {
            rounds = held.Rounds;
        }

        // A round ends when a flying leg is put in another state, or flies on with another start (a go-around of a flying leg).
        if (held is { State: LegState.Flying, StartedAt: { } start } && (leg.State != LegState.Flying || leg.StartedAt != start))
        {
            var end = leg.FinishedAt is { } finished && finished >= start && finished <= now ? finished : now;
            rounds = [.. rounds, new LegRound { From = start, To = end }];
        }

        // A leg put back as flying with the start of its last ended round is that round going on.
        if (leg.State == LegState.Flying && rounds is [.., var last] && leg.StartedAt == last.From)
        {
            rounds = rounds[..^1];
        }

        return leg with { Rounds = rounds };
    }
}
