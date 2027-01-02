using System.Net.NetworkInformation;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// Where the machines that this one is paired with are looked for, by all that talk to them: the node (its peers, their event streams, the word to the fleet), the command line, <c>pilot mcp</c> and the windows. They name a machine,
/// and each connection finds it (<see cref="NodeClient.Paired"/>). Tried are the address it was proved at last and the one before that, its SSH forward, and what is announced under its name or its computer's. Anybody can announce any name at any address,
/// so nothing goes by an announcement but one more attempt. The address at which it proves its key is kept with what is held for it, where every program of this user finds it.
/// </summary>
/// <param name="held">What is held for them, with where each was proved last.</param>
/// <param name="discover">What hears the nodes on the LAN: what a running discovery hears now, or a listening of its own.</param>
/// <param name="ssh">The nodes added over SSH, each with its forward; null for none.</param>
/// <param name="remotely">How a machine is reached that is not on this network; null where that is not tried, as by the node for itself: what two nodes do together is not possible remotely.</param>
/// <param name="network">Which network this machine is on now, in any words that are others on another one; a test's own, and else the addresses that it has.</param>
public sealed class Whereabouts(HeldGrants held, NodeTargets.PeerDiscovery discover, SshNodeFile? ssh = null, TimeProvider? time = null, IRemoteWay? remotely = null, Func<string>? network = null)
{
    // The pairings of the machines that were reached remotely last, each with the network that this one was on: on another the machine may be there, and is looked for as at first.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _remote = new(StringComparer.Ordinal);

    private readonly Func<string> _network = network ?? AddressesHere;

    /// <summary>How long is listened at least. A node announces itself once a second, so this hears all that are there and not only the first to speak.</summary>
    private static readonly TimeSpan OneRound = LanDiscovery.BeaconInterval + TimeSpan.FromMilliseconds(200);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// For a program that runs no discovery: it listens for the moment that it has to (<see cref="NodeTargets.DiscoverAsync"/>), takes the forwards that are beside what is held, and reaches a machine that is not on this network in the
    /// program's own way (<see cref="NodeTargets.Remotely"/>).
    /// </summary>
    public static Whereabouts Of(HeldGrants held, NodeTargets.PeerDiscovery? discover = null) =>
        new(held, discover ?? ((listen, cancellationToken, enough) => NodeTargets.DiscoverAsync(listen, cancellationToken, enough)), SshNodeFile.In(Path.GetDirectoryName(Path.GetFullPath(held.FilePath)) ?? NodeSocket.DefaultDataFolder),
            remotely: NodeTargets.Remotely);

    /// <summary>A client of <paramref name="machine"/>, wherever it is.</summary>
    /// <param name="given">Where whoever asks has it from. It is tried with the addresses on record, and what came of it is said before what came of those.</param>
    public NodeClient Connect(HeldGrant machine, string? given = null) =>
        NodeClient.Paired(machine.Token, machine.Name, held.Keys, new Places(this, machine, given), new[] { given, machine.Address }.FirstOrDefault(NodeClient.IsAddress));

    /// <summary>Where <paramref name="machine"/> is looked for first: where it was proved last, else its forward, else where it is announced among <paramref name="heard"/>. Null when there is nowhere to look.</summary>
    public string? FirstPlaceOf(HeldGrant machine, IReadOnlyList<LanPeer> heard) => RecordedFor(machine, null).Concat(AnnouncedFor(machine, heard)).FirstOrDefault();

    /// <summary>Whether <paramref name="peer"/> announces itself under <paramref name="machine"/>'s name, or as its computer: a machine that was given another name is found by that until it has said so.</summary>
    public static bool IsAnnouncedAs(LanPeer peer, HeldGrant machine) =>
        Same(peer.Properties.GetValueOrDefault("machine"), machine.Name) || machine.Host is { Length: > 0 } && Same(peer.MachineName, machine.Host);

    private static IEnumerable<string> AnnouncedFor(HeldGrant machine, IReadOnlyList<LanPeer> heard) => heard.Where(p => IsAnnouncedAs(p, machine)).Select(p => p.EndPoint.ToString());

    private static bool Same(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // A forward is found by the machine's name.
    private string? ForwardOf(HeldGrant machine) => ssh?.Read().FirstOrDefault(f => Same(f.Name, machine.Name))?.Local;

    // The forward's file is read by whoever goes on to it.
    private IEnumerable<string> RecordedFor(HeldGrant machine, string? given)
    {
        if (given is { Length: > 0 })
        {
            yield return given;
        }
        if (machine.Address.Length > 0)
        {
            yield return machine.Address;
        }
        if (ForwardOf(machine) is { } forward)
        {
            yield return forward;
        }
    }

    private sealed class Places(Whereabouts of, HeldGrant machine, string? given) : IPairedPlaces
    {
        // Read for each connection: another program of this user may have found the machine somewhere else since, and it may have another name.
        private HeldGrant Now => of.Held(machine);

        public IReadOnlyList<string> Recorded() => [.. of.RecordedFor(Now, given)];

        public IReadOnlyList<string> Earlier() => [Now.Before];

        public Task<IReadOnlyList<string>> AnnouncedAsync(CancellationToken cancellationToken) => of.AnnouncedAsync(Now, cancellationToken);

        public void Proved(string address) => of.Keep(Now, address);

        public IRemoteWay? Remotely => of.Remotely;

        public bool WasRemote
        {
            get => of._remote.TryGetValue(machine.Token, out var on) && on == of._network();
            set
            {
                if (value)
                {
                    of._remote[machine.Token] = of._network();
                }
                else
                {
                    of._remote.TryRemove(machine.Token, out _);
                }
            }
        }
    }

    private IRemoteWay? Remotely => remotely;

    private static string AddressesHere()
    {
        try
        {
            return string.Join(' ', NetworkInterface.GetAllNetworkInterfaces()
                .Where(one => one.OperationalStatus == OperationalStatus.Up && one.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(one => one.GetIPProperties().UnicastAddresses).Select(one => one.Address.ToString()).Order(StringComparer.Ordinal));
        }
        catch (NetworkInformationException)
        {
            return "";
        }
    }

    private HeldGrant Held(HeldGrant machine) => held.Entries.FirstOrDefault(e => e.Token == machine.Token) ?? machine;

    private async Task<IReadOnlyList<string>> AnnouncedAsync(HeldGrant machine, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        try
        {
            return [.. AnnouncedFor(machine, await discover(NodeTargets.DefaultListen, cancellationToken, heard => _time.GetElapsedTime(started) >= OneRound && heard.Any(p => IsAnnouncedAs(p, machine))).ConfigureAwait(false))];
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException)
        {
            // Where nothing can be listened to, nothing is announced.
            return [];
        }
    }

    private void Keep(HeldGrant machine, string address)
    {
        // A forward is on record by itself, and starts on this machine: what is kept is where the other machine is.
        if (Same(address, ForwardOf(machine)))
        {
            return;
        }
        try
        {
            held.KeepProved(machine, address);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is found again as it was now.
        }
    }
}
