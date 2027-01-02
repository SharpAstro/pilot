using System.Net;
using System.Net.Sockets;
using LAN.Lib;

namespace Pilot.Contracts;

/// <summary>Where a paired machine may be. A client of it (<see cref="NodeClient.Paired"/>) asks this for each connection anew, as a machine moves while the client lives.</summary>
public interface IPairedPlaces
{
    /// <summary>The addresses this machine has on record for it, the one it was proved at last before the others.</summary>
    IReadOnlyList<string> Recorded();

    /// <summary>The addresses where it was before (<see cref="HeldGrant.Before"/>). They are tried beside those on record, and what comes of them is not told.</summary>
    IReadOnlyList<string> Earlier() => [];

    /// <summary>The addresses that are announced for it on the network, where anybody can announce anything.</summary>
    Task<IReadOnlyList<string>> AnnouncedAsync(CancellationToken cancellationToken);

    /// <summary>It proved its key at <paramref name="address"/>, and a connection is open there.</summary>
    void Proved(string address);

    /// <summary>How it is reached when it is not on this network; null where it is only looked for here.</summary>
    IRemoteWay? Remotely => null;

    /// <summary>Whether it was reached that way last, and so is most likely still not on this network.</summary>
    bool WasRemote
    {
        get => false;
        set
        {
        }
    }
}

/// <summary>
/// Finds a paired machine by its key (<see cref="SealedConnection"/>). An address says where to look and never who is there, so all that may be right are tried side by side, and the first at which the key is proved is the one.
/// <para><b>What goes first.</b> The addresses on record and where it was before, all at once. Those that are announced follow when none of the others has proved the key within <see cref="HeadStart"/>, or when all of them have failed. So a machine that is
/// where it was is not looked for elsewhere, and one that has moved is found a moment later.</para>
/// <para><b>What an announcement can do.</b> It adds one attempt, which holds up no other. It takes the place of no address on record: when the key was proved where it says, the address before stays beside it. There are <see cref="MostTried"/> attempts in all, and when more are announced than are left of
/// them, chance says which: whatever is announced beside it, an address has its turn after a while. And when nobody proves the key, what is said is what came of the addresses on record.</para>
/// </summary>
internal static class PairedSearch
{
    /// <summary>How long the addresses on record have before the announced ones are tried as well. A machine on the same network answers in a few milliseconds, and a busy one, or one far away, within this.</summary>
    public static readonly TimeSpan HeadStart = TimeSpan.FromMilliseconds(500);

    /// <summary>How many addresses one connection tries at most.</summary>
    public const int MostTried = 8;

    private enum Place { Recorded, Earlier, Announced }

    private sealed record Attempt(string Address, Place Place, SealedStream? Connection, Exception? Failure);

    /// <summary>The connection to the machine that holds <paramref name="peer"/>, and the address it was found at.</summary>
    /// <param name="headStart">A test's own <see cref="HeadStart"/>.</param>
    /// <exception cref="SealedRefusedException">What answers at an address on record did not prove the key.</exception>
    public static async Task<(SealedStream Connection, string Address)> FindAsync(IPairedPlaces places, LanDeviceKey own, LanPeerKey peer, string name, CancellationToken cancellationToken, TimeSpan? headStart = null)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stop = over.Token;
        string[] recorded = [.. places.Recorded().Where(NodeClient.IsAddress).Distinct(StringComparer.OrdinalIgnoreCase).Take(MostTried)];
        string[] earlier = [.. places.Earlier().Where(NodeClient.IsAddress).Except(recorded, StringComparer.OrdinalIgnoreCase).Take(MostTried - recorded.Length)];
        var (running, failed) = (new List<Task<Attempt>>(), new List<Attempt>());
        running.AddRange(recorded.Select(at => TryAsync(at, Place.Recorded, own, peer, name, stop)));
        running.AddRange(earlier.Select(at => TryAsync(at, Place.Earlier, own, peer, name, stop)));
        try
        {
            var found = await FirstAsync(running, failed, Task.Delay(headStart ?? HeadStart, stop)).ConfigureAwait(false);
            if (found is null)
            {
                // The others go on meanwhile: listening to the network can take a while.
                var asked = places.AnnouncedAsync(stop);
                found = await FirstAsync(running, failed, asked).ConfigureAwait(false);
                if (found is null)
                {
                    var announced = (await asked.ConfigureAwait(false)).Where(NodeClient.IsAddress).Except([.. recorded, .. earlier], StringComparer.OrdinalIgnoreCase);
                    running.AddRange(Some(announced, MostTried - recorded.Length - earlier.Length).Select(at => TryAsync(at, Place.Announced, own, peer, name, stop)));
                    found = await FirstAsync(running, failed, until: null).ConfigureAwait(false);
                }
            }
            if (found is { Connection: { } connection })
            {
                return (connection, found.Address);
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw Nobody(name, recorded, failed);
        }
        finally
        {
            await over.CancelAsync().ConfigureAwait(false);
            _ = EndAsync(running);
        }
    }

    /// <summary>How long a machine is looked for on this network alone. One that is there has answered by then, unless it is very busy: also one with another address than before, which is heard of within one round of announcements.</summary>
    internal static readonly TimeSpan NearFirst = TimeSpan.FromSeconds(2);

    /// <summary>The same for one that was not there the last time, on the same network (<see cref="IPairedPlaces.WasRemote"/>).</summary>
    internal static readonly TimeSpan NearFirstAgain = TimeSpan.FromMilliseconds(250);

    private readonly record struct Reached(Stream? Connection, string? Address, Exception? Failure);

    /// <summary>
    /// The connection to the machine that holds <paramref name="peer"/>, wherever it is: on this network (<see cref="FindAsync"/>), and else remotely (<see cref="IPairedPlaces.Remotely"/>). Less is possible remotely, so this network
    /// has a start, and is still waited for when that did not do. The address is null for a remote connection.
    /// </summary>
    /// <param name="nearFirst">A test's own <see cref="NearFirst"/>.</param>
    /// <exception cref="SealedRefusedException">What answers at an address on record did not prove the key, and it was not reached remotely.</exception>
    /// <exception cref="RemoteWayException">It is not on this network, and was not reached remotely.</exception>
    public static async Task<(Stream Connection, string? Address)> ReachAsync(IPairedPlaces places, LanDeviceKey own, LanPeerKey peer, string name, CancellationToken cancellationToken, TimeSpan? nearFirst = null)
    {
        if (places.Remotely is not { } way)
        {
            return await FindAsync(places, own, peer, name, cancellationToken).ConfigureAwait(false);
        }
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stop = over.Token;
        var near = NearAsync();
        var running = new List<Task<Reached>> { near };
        try
        {
            await Task.WhenAny(near, Task.Delay(nearFirst ?? (places.WasRemote ? NearFirstAgain : NearFirst), stop)).ConfigureAwait(false);
            if (!near.IsCompleted || (await near.ConfigureAwait(false)).Connection is null)
            {
                running.Add(FarAsync());
            }
            Exception here = new IOException($"{name} was not found");
            Exception? remotely = null;
            while (running.Count > 0)
            {
                // Of two that are there at once this network's, which is the first in the list.
                var ended = await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(ended);
                var reached = await ended.ConfigureAwait(false);
                if (reached.Connection is { } connection)
                {
                    places.WasRemote = ended != near;
                    return (connection, reached.Address);
                }
                if (ended == near)
                {
                    here = reached.Failure ?? here;
                }
                else
                {
                    remotely = reached.Failure;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Another machine at its address is what the person has to know of first. And where there is no way but this network's, nothing is said of one.
            if (remotely is null || SealedRefusedException.In(here) is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(here);
            }
            throw new RemoteWayException($"{name} is not on this network, and cannot be reached remotely: {remotely.Message}", here) { Remotely = remotely.Message };
        }
        finally
        {
            await over.CancelAsync().ConfigureAwait(false);
            _ = EndLateAsync(running);
        }

        // Neither throws.
        async Task<Reached> NearAsync()
        {
            try
            {
                var (connection, address) = await FindAsync(places, own, peer, name, stop).ConfigureAwait(false);
                return new(connection, address, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new(null, null, ex);
            }
        }

        async Task<Reached> FarAsync()
        {
            try
            {
                return new(await way.OpenAsync(peer, name, stop).ConfigureAwait(false), null, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new(null, null, ex);
            }
        }
    }

    // One that came about a moment after the other is a connection too, and is closed.
    private static async Task EndLateAsync(List<Task<Reached>> others)
    {
        foreach (var other in others)
        {
            if ((await other.ConfigureAwait(false)).Connection is { } late)
            {
                await late.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary><paramref name="most"/> of <paramref name="announced"/>, each as likely as any other: an order would be one that whoever announces can choose a place in.</summary>
    internal static string[] Some(IEnumerable<string> announced, int most)
    {
        string[] all = [.. announced];
        if (all.Length <= most)
        {
            return all;
        }
        Random.Shared.Shuffle(all);
        return all[..most];
    }

    // The first of them at which the key is proved; null once all have failed, or until is over.
    private static async Task<Attempt?> FirstAsync(List<Task<Attempt>> running, List<Attempt> failed, Task? until)
    {
        while (running.Count > 0)
        {
            if (await Task.WhenAny(until is null ? running : [.. running, until]).ConfigureAwait(false) is not Task<Attempt> ended)
            {
                return null;
            }
            running.Remove(ended);
            var attempt = await ended.ConfigureAwait(false);
            if (attempt.Connection is not null)
            {
                return attempt;
            }
            failed.Add(attempt);
        }
        return null;
    }

    // Never throws: whatever goes wrong at an address is that address's. At one that is not on record the key has to be proved within the time to connect, so that what only takes the connection is not waited for longer than a machine that is off.
    private static async Task<Attempt> TryAsync(string address, Place place, LanDeviceKey own, LanPeerKey peer, string name, CancellationToken cancellationToken)
    {
        Socket? socket = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(NodeClient.ConnectLimit);
            socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(NodeClient.EndPointOf(address), limit.Token).ConfigureAwait(false);
            return new(address, place, await SealedConnection.AskAsync(new NetworkStream(socket, ownsSocket: true), own, peer, name, place == Place.Recorded ? cancellationToken : limit.Token).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            socket?.Dispose();
            return new(address, place, null, ex switch
            {
                OperationCanceledException when !cancellationToken.IsCancellationRequested => new TimeoutException($"nothing answered at {address} within {NodeClient.ConnectLimit.TotalSeconds:0} s", ex),
                SealedRefusedException refused => new SealedRefusedException(refused.Message, refused) { At = address },
                _ => ex,
            });
        }
    }

    // One that proved the key as well, a moment after the first, is a connection too, and is closed.
    private static async Task EndAsync(List<Task<Attempt>> others)
    {
        foreach (var other in others)
        {
            if ((await other.ConfigureAwait(false)).Connection is { } late)
            {
                await late.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // Why there is no connection. The addresses on record count: another machine that answers there says more than nobody there does. What answers elsewhere is only told of beside it, as anybody can announce the machine's name.
    private static Exception Nobody(string name, string[] recorded, List<Attempt> failed)
    {
        var here = failed.Where(f => f.Place == Place.Recorded).OrderBy(f => f.Failure is not SealedRefusedException).ThenBy(f => Array.IndexOf(recorded, f.Address)).FirstOrDefault()?.Failure;
        var elsewhere = failed.FirstOrDefault(f => f is { Place: Place.Announced, Failure: SealedRefusedException })?.Address;
        if (here is SealedRefusedException refused && elsewhere is not null)
        {
            return new SealedRefusedException($"{refused.Message.TrimEnd('.')}. Nor did what is announced as {name} at {elsewhere}: when that is {name} now, set up anew, it is the one to pair with", refused) { At = refused.At, NamesAnother = true };
        }
        if (here is not null && elsewhere is null)
        {
            return here;
        }
        var said = here?.Message.TrimEnd('.') ?? $"no address of {name} is known here";
        return new IOException(elsewhere is not null
            ? $"{said}, and what is announced as {name} at {elsewhere} did not prove the key it was paired with. If {name} was set up anew, pair the two again: pilot connect {elsewhere}"
            : $"{said}, and {(failed.All(f => f.Place != Place.Announced) ? "nothing announces it on the network" : $"nobody answered where {name} is announced")}", here);
    }
}
