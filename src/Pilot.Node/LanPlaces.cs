using System.Net;
using System.Net.Sockets;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The places on the LAN port for connections whose other end was not let in yet. All of these connections share them, and <b>when they are taken, the newest gets one all the same</b>: the address
/// that has the most gives up its oldest. So whoever opens one connection after another uses up its own. A machine that comes from another address keeps its place until it has proved who it is, and from
/// then on it takes none.
/// <para><b>An IPv6 network counts as one address</b> (a /64), as whoever has one address there has as many as they like. All the machines at home are in the same one, though. So in the network that has the
/// most it is again the address with the most that gives up its oldest, and whoever opens many there leaves the others their places.</para>
/// <para><b>What that gives.</b> A machine with one connection gives up its place only when its network has the most and no address there has two. An IPv4 address is a network by itself, so there
/// it takes as many other addresses as there are places (<see cref="Places"/>). What no counting can stop is a new address for each connection in the machine's own IPv6 network, as each of them looks like one
/// machine more: then it has its place until as many others have come as there are places.</para>
/// <para><b>How long it needs its place.</b> It waits until the hellos that came before its own are answered, and there are no more of these than places. Four are answered at a time
/// (<see cref="SealedConnection"/>) and each takes about 6 ms of a core, so that is half a second of the ten that it has.</para>
/// <para><b>What they cost.</b> For such a connection the node keeps what was read ahead (<see cref="ReadAhead"/>), the headers of one request (the server takes 32 KB), a short body
/// (<see cref="OpenRoutes.MostInAsk"/>) and what it answers: a few hundred KB for one that does its worst, and some 100 MB for all of them, however many ask.</para>
/// </summary>
internal sealed class LanPlaces(int places = LanPlaces.Places)
{
    /// <summary>More than a home network has IPv4 addresses, which is 254, and far more than the programs of one machine open at once.</summary>
    public const int Places = 256;

    /// <summary>How much of what a connection sends is taken in before somebody here reads it. The server would take 1 MB, for whoever sends it.</summary>
    public const int ReadAhead = 64 * 1024;

    private readonly Lock _gate = new();

    // By the network they come from, the oldest first.
    private readonly Dictionary<IPAddress, List<Place>> _taken = [];
    private int _count;
    private long _arrived;

    /// <summary>How many are taken.</summary>
    public int Taken
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>Takes a place for a connection from <paramref name="from"/>. <paramref name="close"/> ends that connection, should it have to give the place up, and is told the address.</summary>
    public Place Take(IPAddress? from, Action<IPAddress> close)
    {
        var place = new Place(this, from is { IsIPv4MappedToIPv6: true } ? from.MapToIPv4() : from ?? IPAddress.None, close);
        Enter(place);
        return place;
    }

    // The /64 of an IPv6 address, and an IPv4 address itself.
    private static IPAddress NetworkOf(IPAddress from)
    {
        if (from.AddressFamily is not AddressFamily.InterNetworkV6)
        {
            return from;
        }
        var network = from.GetAddressBytes();
        network.AsSpan(8).Clear();
        return new IPAddress(network);
    }

    private void Enter(Place place)
    {
        Place? gone = null;
        lock (_gate)
        {
            if (place.IsTaken || place.IsOver)
            {
                return;
            }
            place.IsTaken = true;
            place.Arrived = _arrived++;
            if (!_taken.TryGetValue(place.Network, out var same))
            {
                _taken[place.Network] = same = [];
            }
            same.Add(place);
            if (++_count > places && OldestOfTheMost() is { } oldest)
            {
                gone = oldest;
                gone.IsOver = true;
                Free(gone);
            }
        }
        gone?.Close();
    }

    // Under the gate: the network that has the most, there the address that has the most, and of that the oldest. Of two that have as many it is the one whose oldest came first.
    private Place? OldestOfTheMost() =>
        _taken.Values.MaxBy(static n => (n.Count, -n[0].Arrived))?.GroupBy(static p => p.From).MaxBy(static a => (a.Count(), -a.First().Arrived))?.First();

    private void Leave(Place place, bool over)
    {
        lock (_gate)
        {
            place.IsOver |= over;
            Free(place);
        }
    }

    // Under the gate.
    private void Free(Place place)
    {
        if (!place.IsTaken)
        {
            return;
        }
        place.IsTaken = false;
        _count--;
        var same = _taken[place.Network];
        same.Remove(place);
        if (same.Count == 0)
        {
            _taken.Remove(place.Network);
        }
    }

    /// <summary>The place of one connection: a feature of the connection, so of every request that comes over it. Disposed when the connection is over.</summary>
    internal sealed class Place(LanPlaces all, IPAddress from, Action<IPAddress> close) : IDisposable
    {
        internal IPAddress From => from;

        internal IPAddress Network { get; } = NetworkOf(from);

        internal long Arrived { get; set; }

        internal bool IsTaken { get; set; }

        /// <summary>Set once the connection has ended or has to: nothing that is said of it after that takes a place.</summary>
        internal bool IsOver { get; set; }

        internal void Close() => close(from);

        /// <summary>Says whether the other end is let in now, as each request finds out. While it is, the connection takes no place; when it is no more, it takes one again.</summary>
        public void LetIn(bool now)
        {
            if (now)
            {
                all.Leave(this, over: false);
            }
            else
            {
                all.Enter(this);
            }
        }

        public void Dispose() => all.Leave(this, over: true);
    }
}
