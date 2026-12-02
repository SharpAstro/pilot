using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// Whether a session has outlived its purpose: its flight landed, or the node stopped it for a land, a merge or a ground. The node's resumes,
/// nudges and compactions skip such a session, and the sweep rings for one still running. The messenger checks a held say again
/// when the limit ends and refuses the node's own resume of a wound-down session.
/// </summary>
public static class WindDown
{
    /// <summary>Why <paramref name="row"/> is wound down, or null when it is not.</summary>
    public static string? Why(NodeState state, SessionLedger? ledger, SessionRow row) => Why(state, ledger?.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]), row);

    /// <summary>Why <paramref name="row"/> is wound down, given its ledger <paramref name="entry"/> already looked up, or null when it is not.</summary>
    public static string? Why(NodeState state, SessionLedgerEntry? entry, SessionRow row)
    {
        if (row.Flight is { } code && state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.Ordinal)) is { State: FlightState.Landed })
        {
            return $"{code} has landed";
        }
        if (entry is { EndReason: SessionEndReasons.Landed or SessionEndReasons.Merged or SessionEndReasons.PrRoundEnded or SessionEndReasons.Planned })
        {
            return entry.EndReason;
        }
        return Grounded(entry) ? SessionEndReasons.Grounded : null;
    }

    /// <summary>
    /// Whether the node ended the session for a ground (#962): its ledger's end reason, which the end-session puts after who ended it, carries
    /// <see cref="SessionEndReasons.Grounded"/>. Such a session is never resumed: the release starts its role afresh.
    /// </summary>
    public static bool Grounded(SessionLedgerEntry? entry) =>
        entry is { EndReason: { } reason } && reason.Contains(SessionEndReasons.Grounded, StringComparison.Ordinal);

    /// <summary>Whether the session known by <paramref name="id"/> (a row id) is wound down; false for one no row knows.</summary>
    public static bool Is(NodeState state, SessionLedger? ledger, string id) =>
        state.Sessions().FirstOrDefault(s => s.Id == id) is { } row && Why(state, ledger, row) is not null;
}
