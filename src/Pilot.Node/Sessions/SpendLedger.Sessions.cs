namespace Pilot.Node.Sessions;

/// <summary>
/// One session's spend as the ledger holds it (#955): its tokens as the flight page counts them (<see cref="SpendEntry.Tokens"/>), its weighted
/// twentieths, and the dollars of the messages whose model has a price (<see cref="ModelPrices"/>). The leg, role, round and model are those of
/// the session's latest message. A value: a reader of every session makes no object for each.
/// </summary>
public readonly record struct SessionSpend(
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
    DateTimeOffset LastAt,
    DateTimeOffset FirstAt);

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
        public DateTimeOffset FirstAt = DateTimeOffset.MaxValue;

        // What the session's earliest message said it was: the waste rules read these for a session whose first message left the window.
        public string? HeadName;
        public string? HeadFlight;
        public string? HeadLeg;
        public string HeadRole = "";
        public int HeadRound;
    }

    private sealed class RoundSum
    {
        public long Messages;
        public long Tokens;
        public long Twentieths;

        public void Add(in SpendHeld e, int sign)
        {
            Messages += sign;
            Tokens += sign * e.Tokens;
            Twentieths += sign * e.Usage.WeightedTwentieths;
        }
    }

    private sealed class LegSum
    {
        public long Messages;
        public long Tokens;
        public long Twentieths;
        public readonly Dictionary<int, RoundSum> Rounds = [];
    }

    private sealed class FlightSum
    {
        public string? Name;
        public long Messages;
        public long Tokens;
        public long Twentieths;
        public DateTimeOffset FirstAt = DateTimeOffset.MaxValue;
        public readonly Dictionary<string, LegSum> Legs = new(StringComparer.Ordinal);
    }

    // One sum per flight, per leg and round, kept as messages come in like the session sums: the flight's whole history without its messages. Under _lock.
    private readonly Dictionary<string, FlightSum> _flightSums = new(StringComparer.OrdinalIgnoreCase);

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
    private void Account(SpendHeld? held, in SpendHeld now)
    {
        _version++;
        _byFlight = null;
        AccountFlight(held, now);
        var of = now.Origin;
        if (held is { } before && _sessionSums.TryGetValue(before.Origin.Session, out var old))
        {
            Add(old, before, -1);
        }
        if (!_sessionSums.TryGetValue(of.Session, out var sum))
        {
            _sessionSums[of.Session] = sum = new SessionSum();
        }
        Add(sum, now, 1);
        if (now.At < sum.FirstAt)
        {
            sum.FirstAt = now.At;
            sum.HeadName = of.Name;
            sum.HeadFlight = of.Flight;
            sum.HeadLeg = of.Leg;
            sum.HeadRole = of.Role;
            sum.HeadRound = of.Round;
        }
        if (now.At >= sum.LastAt)
        {
            sum.LastAt = now.At;
            sum.Flight = of.Flight;
            sum.Leg = of.Leg;
            sum.Role = of.Role;
            sum.Round = of.Round;
            sum.Model = of.Model;
        }
    }

    private void AccountFlight(SpendHeld? held, in SpendHeld now)
    {
        if (held is { Origin.Flight: { } was } before && _flightSums.TryGetValue(was, out var old))
        {
            AddTo(old, before, -1);
        }
        if (now.Origin.Flight is not { } flight)
        {
            return;
        }
        if (!_flightSums.TryGetValue(flight, out var sum))
        {
            _flightSums[flight] = sum = new FlightSum();
        }
        AddTo(sum, now, 1);
        if (now.At < sum.FirstAt)
        {
            sum.FirstAt = now.At;
            sum.Name = flight;
        }
    }

    private static void AddTo(FlightSum sum, in SpendHeld e, int sign)
    {
        sum.Messages += sign;
        sum.Tokens += sign * e.Tokens;
        sum.Twentieths += sign * e.Usage.WeightedTwentieths;
        var leg = e.Origin.Leg ?? "-";
        if (!sum.Legs.TryGetValue(leg, out var legSum))
        {
            sum.Legs[leg] = legSum = new LegSum();
        }
        legSum.Messages += sign;
        legSum.Tokens += sign * e.Tokens;
        legSum.Twentieths += sign * e.Usage.WeightedTwentieths;
        if (!legSum.Rounds.TryGetValue(e.Origin.Round, out var round))
        {
            legSum.Rounds[e.Origin.Round] = round = new RoundSum();
        }
        round.Add(e, sign);
    }

    private static void Add(SessionSum sum, in SpendHeld entry, int sign)
    {
        sum.Tokens += sign * entry.Tokens;
        sum.Twentieths += sign * entry.Usage.WeightedTwentieths;
        if (ModelPrices.Dollars(entry.Usage.WeightedTwentieths, entry.Origin.Model) is { } dollars)
        {
            sum.Dollars += sign * dollars;
            sum.PricedMessages += sign;
        }
    }

    /// <summary>Every session's sum, in no order: a copy, built from the per-session sums and never from the messages.</summary>
    public IReadOnlyList<SessionSpend> Sessions()
    {
        var all = new List<SessionSpend>();
        EachSession(all.Add);
        return all;
    }

    /// <summary>
    /// Gives <paramref name="read"/> every session's sum, one after the other, in no order and with no copy of them all: the ledger has thousands of
    /// sessions, and the cost of a choice reads them after every message. Called under the ledger's lock, so <paramref name="read"/> takes no lock and asks the ledger nothing.
    /// </summary>
    /// <returns>The <see cref="Version"/> the sums are of.</returns>
    public long EachSession(Action<SessionSpend> read)
    {
        lock (_lock)
        {
            foreach (var (session, sum) in _sessionSums)
            {
                read(new SessionSpend(session, sum.Flight, sum.Leg, sum.Role, sum.Round, sum.Model,
                    sum.Tokens, sum.Twentieths, sum.Dollars, sum.PricedMessages > 0, sum.LastAt, sum.FirstAt));
            }
            return _version;
        }
    }
}
