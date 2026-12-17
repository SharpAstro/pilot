namespace Pilot.Node.Sessions;

/// <summary>
/// One session's spend as the ledger holds it (#955): its tokens as the flight page counts them (<see cref="SpendEntry.Tokens"/>), its weighted
/// twentieths, and the dollars of the messages whose model has a price (<see cref="ModelPrices"/>). The leg, role, round and model are those of
/// the session's latest message.
/// </summary>
public sealed record SessionSpend(
    string Session,
    string? Flight,
    string? Leg,
    string Role,
    int Round,
    string? Model,
    long Tokens,
    long Twentieths,
    decimal Dollars,
    bool Priced,
    DateTimeOffset LastAt);

public sealed partial class SpendLedger
{
    private sealed class SessionSum
    {
        public string? Flight;
        public string? Leg;
        public string Role = "";
        public int Round;
        public string? Model;
        public long Tokens;
        public long Twentieths;
        public decimal Dollars;
        public int PricedMessages;
        public DateTimeOffset LastAt = DateTimeOffset.MinValue;
    }

    // One sum per session, kept as messages come in (a message that grew is taken off and put on again), so a reader never scans the entries:
    // the cost of a choice reads these, and a burst of messages only moves the sums of the sessions it belongs to. Under _lock.
    private readonly Dictionary<string, SessionSum> _sessionSums = new(StringComparer.Ordinal);
    private long _version;

    /// <summary>Counts every change of what the ledger holds; a reader that caches something derived from <see cref="Sessions"/> keeps it until this moves.</summary>
    public long Version
    {
        get
        {
            lock (_lock)
            {
                return _version;
            }
        }
    }

    // Takes the entry the ledger held (if any) off its session's sum and puts the new one on. Under _lock.
    private void Account(SpendEntry? held, SpendEntry now)
    {
        _version++;
        if (held is not null && _sessionSums.TryGetValue(held.Session, out var old))
        {
            Add(old, held, -1);
        }
        if (!_sessionSums.TryGetValue(now.Session, out var sum))
        {
            _sessionSums[now.Session] = sum = new SessionSum();
        }
        Add(sum, now, 1);
        if (now.At >= sum.LastAt)
        {
            sum.LastAt = now.At;
            sum.Flight = now.Flight;
            sum.Leg = now.Leg;
            sum.Role = now.Role;
            sum.Round = now.Round;
            sum.Model = now.Model;
        }
    }

    private static void Add(SessionSum sum, SpendEntry entry, int sign)
    {
        sum.Tokens += sign * entry.Tokens;
        sum.Twentieths += sign * entry.Usage.WeightedTwentieths;
        if (ModelPrices.Dollars(entry.Usage.WeightedTwentieths, entry.Model) is { } dollars)
        {
            sum.Dollars += sign * dollars;
            sum.PricedMessages += sign;
        }
    }

    /// <summary>Every session's sum, in no order: a copy, built from the per-session sums and never from the messages.</summary>
    public IReadOnlyList<SessionSpend> Sessions()
    {
        lock (_lock)
        {
            return [.. _sessionSums.Select(p => new SessionSpend(p.Key, p.Value.Flight, p.Value.Leg, p.Value.Role, p.Value.Round, p.Value.Model,
                p.Value.Tokens, p.Value.Twentieths, p.Value.Dollars, p.Value.PricedMessages > 0, p.Value.LastAt))];
        }
    }
}
