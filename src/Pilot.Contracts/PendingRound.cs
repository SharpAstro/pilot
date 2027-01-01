namespace Pilot.Contracts;

/// <summary>
/// A go-around the node accepted and cannot start yet (pilot #1993): its flight is held or on hold, or admission holds it. Stored on its leg
/// (<see cref="LegRow.PendingRound"/>) in the write that accepts it, so neither a sweep that cannot send it nor a node restart loses the
/// answer. The sweep sends it, as it was asked, once the wait ends.
/// </summary>
public sealed record PendingRound
{
    /// <summary>The go-around's words, as its command carried them.</summary>
    public string[] Args { get; init => field = value ?? []; } = [];

    /// <summary>Who asked for it (<see cref="CommandRequest.Who"/>), so caps and holds judge the send as they would the ask.</summary>
    public required string Who { get; init; }

    /// <summary>Whether a Claude session asked it (<see cref="CommandRequest.Agent"/>).</summary>
    public bool Agent { get; init; }

    /// <summary>The person's own words the watchtower's send carried (<see cref="CommandRequest.PersonsWord"/>); null otherwise.</summary>
    public string? PersonsWord { get; init; }

    /// <summary>The grant of the other machine that asked it (<see cref="CommandRequest.Grant"/>), with <see cref="Machine"/>; null for this machine.</summary>
    public string? Grant { get; init; }

    /// <summary>The key of that machine: the round is not sent once it may no longer command this node.</summary>
    public string? Machine { get; init; }

    /// <summary>The device it came from over a remote connection (<see cref="CommandRequest.Remote"/>); null otherwise.</summary>
    public string? Remote { get; init; }

    public required DateTimeOffset Since { get; init; }

    /// <summary>The review's findings, when this is a findings round: its Handled line and its card say them.</summary>
    public string? Findings { get; init; }

    /// <summary>Whether it was accepted for a done leg for a reason the row does not show (a card's offer, an answered design question).</summary>
    public bool DoneLeg { get; init; }

    /// <summary>The leg with a round waiting, the first in order when several have one; null when none does.</summary>
    public static LegRow? Of(IEnumerable<LegRow> legs) => legs.Where(l => l.PendingRound is not null).OrderBy(l => l.Order).FirstOrDefault();

    /// <summary>What a status line says of it: <c>leg parser goes round again, waiting for PIL5 to land</c>.</summary>
    public static string Says(LegRow leg, string? waitsFor) =>
        waitsFor is { Length: > 0 } ? $"leg {leg.Name} goes round again, {waitsFor}" : $"leg {leg.Name} goes round again";
}
