using Pilot.Contracts;

namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>
    /// The card that holds a busy-process raise for another process of the same chain (PIL1884): the newest card of this <paramref name="kind"/>
    /// about another subject that a person dismissed or an investigator settled, closed within <see cref="DismissalHolds"/>, whose process has
    /// the same image name (any case) and shares one ancestor with <paramref name="process"/>: the same pid with the same start, so a script
    /// runner that is gone, or whose pid another process has taken, holds nothing. A card stored before this change has no process and never
    /// matches. Null when <paramref name="process"/> names no ancestor or nothing holds. Under the lock.
    /// </summary>
    private CardRow? ChainHoldOf(string kind, string subject, CardProcess? process, DateTimeOffset now)
    {
        if (process is not { Ancestors.Length: > 0 })
        {
            return null;
        }
        return _cards.Values
            .Where(c => c.Kind == kind && c.Subject != subject && c.Process is { } before
                && (IsPersonsDismissal(c) || IsInvestigatorsSettling(c))
                && c.ClosedAt is { } closed && now - closed < DismissalHolds
                && string.Equals(before.Name, process.Name, StringComparison.OrdinalIgnoreCase)
                && before.Ancestors.Any(a => process.Ancestors.Any(b => a.Pid == b.Pid && global::Pilot.Node.Flights.ProcessIdentity.SameStart(a.Start, b.Start))))
            .OrderByDescending(c => c.ClosedAt)
            .FirstOrDefault();
    }
}
