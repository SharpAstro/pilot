using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// Which node a command goes to, and with what: this machine's over its socket, or one on the LAN by <c>host:port</c>
/// (<c>--node</c>, else <c>PILOT_NODE</c>) with what <c>pilot connect</c> saved for it: the pairing of the two machines, which
/// makes every connection an encrypted one. They are kept per node in this user's own data folder, beside the node's, and nowhere else.
/// </summary>
public static class NodeTargets
{
    public const string EnvironmentVariable = "PILOT_NODE";

    /// <summary>
    /// How this program reaches a paired node that is not on this network (<see cref="OwnNodeWay"/>): a program that a person starts sets it once, as the window and the command line do. Null is not at all, as in the node itself
    /// and in a test, which would else ask the node of whoever runs it.
    /// </summary>
    public static IRemoteWay? Remotely { get; set; }

    /// <summary>
    /// The socket that <paramref name="args"/> names with <c>--node-socket</c>, or null: for <see cref="Remotely"/>, which is set before the command line is read, so that the node it is asked of is the one named.
    /// What stands after <c>--</c> is another program's.
    /// </summary>
    public static string? NamedSocket(IReadOnlyList<string> args)
    {
        const string Option = "--node-socket";
        string? named = null;
        for (var i = 0; i < args.Count && args[i] != "--"; i++)
        {
            if (args[i] == Option && i + 1 < args.Count)
            {
                named = args[++i];
            }
            else if (args[i].StartsWith(Option + "=", StringComparison.Ordinal))
            {
                named = args[i][(Option.Length + 1)..];
            }
        }
        return named;
    }

    /// <summary>How long a name is listened for on the LAN by the live commands.</summary>
    public static readonly TimeSpan DefaultListen = TimeSpan.FromSeconds(3);

    /// <summary>What hears the nodes on the LAN for <see cref="ResolveAsync"/>: <see cref="DiscoverAsync"/>, or a test's fixed list that opens no socket.</summary>
    public delegate Task<IReadOnlyList<LanPeer>> PeerDiscovery(TimeSpan listen, CancellationToken cancellationToken, Func<IReadOnlyList<LanPeer>, bool>? enough);

    /// <summary>Where what this user holds for other nodes lives: <c>&lt;data&gt;/client-grants.json</c>, or <c>PILOT_CLIENT_GRANTS</c> (a test's own).</summary>
    public static string TokenFile => HeldGrantFile.OfUser;

    /// <summary>
    /// What this machine is called (<see cref="MachinePrefixes"/>), on another node's cards and before each command that goes there: as its own node (<paramref name="here"/>) says, and with none answering as a
    /// node here would be called by itself.
    /// </summary>
    public static string OwnName(NodeInfo? here) => (here is null ? null : HeldGrants.NameOf(here))
        ?? MachinePrefixes.Normalise(Environment.GetEnvironmentVariable("PILOT_MACHINE")) ?? MachinePrefixes.FromName(Environment.MachineName);

    /// <summary>The nodes added over SSH (<c>ssh-nodes.json</c> in this user's data folder, or <c>PILOT_SSH_NODES</c>, a test's own).</summary>
    public static SshNodeFile SshFile => SshNodeFile.In(NodeSocket.DefaultDataFolder);

    /// <summary>The first loopback port from 47741 up that no entry of <paramref name="used"/> forwards on and that binds now; null when none does within 200 ports.</summary>
    public static int? FreeLocalPort(IReadOnlyList<SshNode> used)
    {
        for (var port = 47741; port < 47741 + 200; port++)
        {
            if (used.Any(e => e.LocalPort == port))
            {
                continue;
            }
            try
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                probe.Start();
                probe.Stop();
                return port;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // Taken by another program: the next one.
            }
        }
        return null;
    }

    /// <summary>
    /// The node <paramref name="node"/> (or <c>PILOT_NODE</c>) names on the LAN, else this machine's on <paramref name="socket"/>.
    /// <paramref name="here"/> is a name <see cref="ResolveAsync"/> found to be this machine's: its socket, whatever <c>PILOT_NODE</c> says.
    /// A paired node that is given with its name is reached wherever it is (<see cref="Whereabouts"/>), heard of through <paramref name="discover"/>, and one given by its address alone there and nowhere else.
    /// </summary>
    public static NodeClient Connect(string? node, string? socket, string? tokenFile = null, bool here = false, PeerDiscovery? discover = null)
    {
        if (here)
        {
            return new NodeClient(NodeSocket.Resolve(socket));
        }
        var target = node ?? (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } fromEnv ? fromEnv : null);
        if (target is not null)
        {
            var held = Held(tokenFile);
            if (!NodeClient.IsEndpoint(target, out var endpoint, out var name))
            {
                // A name is resolved first (ResolveAsync). One that is left is a paired machine's that is nowhere on record, or this machine's own.
                return PairedCalled(held, target) is { } nowhere ? Whereabouts.Of(held, discover).Connect(nowhere) : new NodeClient(NodeSocket.Resolve(socket));
            }
            if (PairedCalled(held, name) is { } paired)
            {
                return Whereabouts.Of(held, discover).Connect(paired, endpoint);
            }
            var at = held.At(endpoint, name);
            return held.Connect(endpoint, new HeldLookup(at?.Name, at?.Token));
        }
        return new NodeClient(NodeSocket.Resolve(socket));
    }

    private static HeldGrant? PairedCalled(HeldGrants held, string? name) => name is null ? null : held.ByName(name);

    /// <summary>
    /// <paramref name="node"/> (or <c>PILOT_NODE</c>) as <see cref="Connect"/> takes it: a <c>host:port</c> as given, and a
    /// node's name (<c>DE1</c>, or the whole announced <c>DE1 DESKTOP-…</c>) or its host's (<c>DESKTOP-…</c>) looked up among
    /// the nodes announcing themselves on the LAN; <c>Here</c> when that node is this machine's, which is then its socket. A
    /// name no node announces is refused with the names heard, never taken for this machine: <c>--node DE1</c> once went to
    /// SE1's node without a word, and a flight meant for DE1 was checked on SE1's disk. A node given by name is answered as <c>SE1@host:port</c>
    /// (<see cref="AsNamed"/>), so its pairing is used wherever it was found.
    /// <para>What is announced is only a hint where to look. A name that something is held under is that machine, which proves it by its key: it is answered at the address on record for it, and the connection finds it when it is
    /// somewhere else by now (<see cref="Whereabouts"/>). Which one is this machine's own that node says itself, on its <paramref name="socket"/>, and not what announces itself under this computer's name.</para>
    /// </summary>
    /// <param name="byName">Whether the caller takes the name alone, for a paired machine that is nowhere on record and not heard either: where this computer can connect remotely (<see cref="Remotely"/>) it may be reached that way, which needs no address.</param>
    public static async Task<(string? Node, bool Here, string? Why)> ResolveAsync(string? node, CancellationToken cancellationToken,
        TimeSpan? listen = null, TimeProvider? time = null, PeerDiscovery? discover = null, SshNodeFile? ssh = null, string? socket = null, bool byName = false)
    {
        var window = listen ?? DefaultListen;
        discover ??= (w, ct, enough) => DiscoverAsync(w, ct, enough, time);
        var target = node ?? (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } fromEnv ? fromEnv : null);
        if (target is null || NodeClient.IsEndpoint(target, out _))
        {
            return (target, false, null);
        }
        // No name has a colon, neither a machine's nor a computer's.
        if (target.Contains(':'))
        {
            return (null, false, $"{PlainText.Line(target, 80)} is no node's address: that is its host and a port from 1 to 65535, as in 192.168.1.20:47731");
        }
        // This machine's own host name is its socket, whether or not its node announces itself on the LAN (no --lan).
        if (string.Equals(target, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return (null, true, null);
        }
        // A node added over SSH is at its forward on this machine's loopback: no LAN listen.
        if ((ssh ?? SshFile).Read().FirstOrDefault(e => string.Equals(e.Name, target, StringComparison.OrdinalIgnoreCase)) is { } forwarded)
        {
            return Found((forwarded.Local, null), forwarded.Name);
        }
        // The name of a paired node, or its host's, finds the pairing, and the address on record for it. The connection goes on from there.
        if ((Held().ByName(target) ?? Held().ByHost(target)) is { } held)
        {
            if (held.Address.Length > 0)
            {
                return Found((held.Address, null), held.Name);
            }
            // One that is nowhere on record is looked for where it is announced.
            var announced = await discover(window, cancellationToken, peers => peers.Any(p => Whereabouts.IsAnnouncedAs(p, held)));
            var somewhere = announced.FirstOrDefault(p => Whereabouts.IsAnnouncedAs(p, held));
            return somewhere is null && byName && Remotely is { } way && await way.IsSetUpAsync(cancellationToken) ? (held.Name, false, null)
                : Found(somewhere is not null ? (somewhere.EndPoint.ToString(), null) : Match(announced, held.Name, window), held.Name);
        }
        if (await IsOwnAsync(target, socket, cancellationToken))
        {
            return (null, true, null);
        }
        // Listened to until the node named is heard, not the whole window: a name costs a beacon's round, not 3 s a command.
        var heard = await discover(window, cancellationToken,
            peers => Match(peers, target, window).Why is null);
        // A name nothing is held under, a host's say: the node's own name is what its beacon says, which only ever makes the connection stricter.
        return Found(Match(heard, target, window), AnnouncedName(Heard(heard, target)));
    }

    // Whether this machine's own node is the one called target; not when none answers.
    private static async Task<bool> IsOwnAsync(string target, string? socket, CancellationToken cancellationToken)
    {
        try
        {
            using var own = new NodeClient(NodeSocket.Resolve(socket));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(HeldGrants.AskTimeout);
            var info = await own.GetNodeAsync(limit.Token);
            return new[] { info.MachinePrefix, $"{info.MachinePrefix} {info.MachineName}" }.Contains(target, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static (string? Node, bool Here, string? Why) Found((string? Node, string? Why) found, string? name) =>
        (found.Node is { } node ? AsNamed(node, name) : null, false, found.Why);

    /// <summary>
    /// The target for the node called <paramref name="name"/> at <paramref name="endpoint"/>: <c>SE1@host:port</c>, whether or not the two are paired now, since what
    /// is resolved is kept (the MCP server's, for as long as it runs) and they may pair meanwhile. Each connection looks for that name's pairing
    /// (<see cref="HeldGrants.At"/>). The address as given when no name is known, or it has not the form of one (<see cref="MachinePrefixes"/>).
    /// </summary>
    internal static string AsNamed(string endpoint, string? name) =>
        MachinePrefixes.Normalise(name) is { } called && NodeClient.IsEndpoint(endpoint, out var address) ? NodeClient.Named(called, address) : endpoint;

    /// <summary>The node's name as <paramref name="peer"/>'s beacon says it, or null. Anybody can announce anything, so only what has the form of a name is taken.</summary>
    public static string? AnnouncedName(LanPeer? peer) => MachinePrefixes.Normalise(peer?.Properties.GetValueOrDefault("machine"));

    /// <summary>
    /// What the node announces itself as in full, its name and its computer's (<c>SE1 DESKTOP-7</c>), on one line: to tell one from another by. What is shown of that is <see cref="ShownAs"/>.
    /// </summary>
    public static string AnnouncedAs(LanPeer peer) => PlainText.Line($"{AnnouncedName(peer)} {peer.MachineName}", 160);

    /// <summary>What a node that announces itself is shown as (<see cref="MachinePrefixes.Shown"/>).</summary>
    public static string ShownAs(LanPeer peer) => MachinePrefixes.Shown(AnnouncedAs(peer)) ?? "a node that gives no name";

    /// <summary>Whether <paramref name="host"/> can be a computer's own name, which its node can be asked for by as well. It goes into lists and is said by the machine itself.</summary>
    public static bool IsHostName(string host) => MachinePrefixes.IsHostName(host);

    private static LanPeer? Heard(IReadOnlyList<LanPeer> peers, string target)
    {
        static bool Same(string? a, string b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return peers.FirstOrDefault(p => Same(p.Properties.GetValueOrDefault("machine"), target) || Same(p.DisplayName, target) || Same(p.MachineName, target));
    }

    /// <summary>
    /// Where the node <paramref name="target"/> names is among <paramref name="peers"/>: by the node's prefix (its <c>machine</c>
    /// property, <c>DE1</c>), its announced name, or its host (<see cref="LanPeer.MachineName"/>).
    /// </summary>
    internal static (string? Node, string? Why) Match(IReadOnlyList<LanPeer> peers, string target, TimeSpan? listened = null)
    {
        var match = Heard(peers, target);
        if (match is null)
        {
            var heard = peers.Count > 0 ? $" (heard: {string.Join(", ", peers.Select(ShownAs))})" : "";
            return (null, $"no node named {target} announced itself on the LAN within {(listened ?? DefaultListen).TotalSeconds:0.##} s{heard}; it may not be announcing (pilot-node --lan): give it as host:port");
        }
        return (match.EndPoint.ToString(), null);
    }

    /// <summary>
    /// <see cref="Connect"/> for a command that may wait: a node at <c>host:port</c> is reached with the grant held under its machine name,
    /// found by the address's hint or by asking the node its name (<see cref="HeldGrants.FindAsync(string, CancellationToken)"/>), so a node that changed network keeps its grant.
    /// A refusal of that grant says so (<see cref="NodeClient.RefusedHeldGrant"/>).
    /// </summary>
    public static async Task<NodeClient> ConnectAsync(string? node, string? socket, CancellationToken cancellationToken, string? tokenFile = null, bool here = false, PeerDiscovery? discover = null)
    {
        var target = node ?? (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } fromEnv ? fromEnv : null);
        var held = Held(tokenFile);
        if (here || target is null || !NodeClient.IsEndpoint(target, out var endpoint, out var name) || PairedCalled(held, name) is not null)
        {
            return Connect(node, socket, tokenFile, here, discover);
        }
        return held.Connect(endpoint, await held.FindAsync(endpoint, name, cancellationToken));
    }

    /// <summary>
    /// A window's <paramref name="target"/> as it connects for as long as it runs: a <c>host:port</c> given without a name is asked its name, as
    /// <see cref="ConnectAsync"/> asks, so a paired node at an address that is not its hint is reached encrypted (<c>SE1@host:port</c>). As given when nothing
    /// answers there.
    /// </summary>
    public static async Task<string> NamedAsync(string target, CancellationToken cancellationToken, string? tokenFile = null)
    {
        if (!NodeClient.IsEndpoint(target, out var endpoint, out var name) || name is not null)
        {
            return target;
        }
        return AsNamed(target, (await Held(tokenFile).FindAsync(endpoint, cancellationToken)).Name);
    }

    /// <summary>This user's held grants: by machine name, with the last address as a hint, over <paramref name="tokenFile"/> or <see cref="TokenFile"/>.</summary>
    public static HeldGrants Held(string? tokenFile = null) => new(tokenFile ?? TokenFile);

    /// <summary>Drops the grant held for <paramref name="endpoint"/> (or the name): that node shows this machine nothing until the two are paired again. False when none was held.</summary>
    public static bool Forget(string endpoint, string? tokenFile = null) => Held(tokenFile).Forget(endpoint);

    /// <summary>
    /// <see cref="Forget"/> as a person means it: a machine of the fleet is taken out of it, on every machine, by this one's node (<paramref name="own"/>), as the others would have it held here
    /// again. Whether it is forgotten, and what to say of it.
    /// </summary>
    public static async Task<(bool Forgotten, string Said)> ForgetAsync(string endpoint, NodeClient own, string who, CancellationToken cancellationToken, string? tokenFile = null)
    {
        var (asked, found) = await FleetGrantAsync(endpoint, own, cancellationToken, tokenFile);
        if (!asked)
        {
            return (false, $"{endpoint} is held as before: this machine's node does not answer, which knows whether {endpoint} is in the fleet and takes it out of it. Start it, then try again");
        }
        if (found is { } grant)
        {
            try
            {
                var taken = await own.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = who }, cancellationToken);
                return taken.Success ? (true, taken.Response?.Way ?? $"{endpoint} is out of the fleet") : (false, $"{endpoint} is still in the fleet: {taken.Error}");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                return (false, $"{endpoint} may still be in the fleet, as this machine's node stopped answering: {ex.Message}");
            }
        }
        Forget(endpoint, tokenFile);
        return (true, $"forgot {endpoint}");
    }

    /// <summary>
    /// What this machine's node (<paramref name="own"/>) grants the machine held as <paramref name="endpoint"/> (its name, or its address), when that is one of the fleet; else null. <c>Asked</c> is false when no node answers
    /// here, and then nothing is known of it.
    /// </summary>
    internal static async Task<(bool Asked, GrantInfo? Grant)> FleetGrantAsync(string endpoint, NodeClient own, CancellationToken cancellationToken, string? tokenFile = null)
    {
        var held = Held(tokenFile);
        if (!PairedNode.TryRead((held.ByName(endpoint) ?? held.At(endpoint))?.Token, out var peer))
        {
            return (true, null);
        }
        try
        {
            return (await own.GrantsAsync(cancellationToken)).Response is { } grants ? (true, grants.FirstOrDefault(g => g.Fleet is not null && g.Key == peer.ToString())) : (false, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return (false, null);
        }
    }

    /// <summary>
    /// The watchtower line of the node at <paramref name="endpoint"/> (<c>GET /api/v1/node</c>), asked with
    /// <paramref name="timeout"/>; a node that does not answer says so, one that keeps none says that, and one this machine is not paired with that.
    /// </summary>
    public static async Task<string> WatchtowerLineAsync(string endpoint, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!NodeClient.IsEndpoint(endpoint, out _))
        {
            return "watchtower: not reached (no address)";
        }
        return InfoLines(await InfoAsync(endpoint, timeout, cancellationToken), $"pilot connect {endpoint}", DateTimeOffset.UtcNow)[0];
    }

    /// <summary>
    /// What <c>pilot nodes</c> prints under a node: its watchtower, its labels and its taints. Of one that did not answer that alone, and of one that does not let this machine in how the two are
    /// paired (<paramref name="pair"/>), as it says nothing else.
    /// </summary>
    public static string[] InfoLines(NodeInfo? info, string pair, DateTimeOffset now) => info switch
    {
        null => ["watchtower: not reached (the node did not answer)"],
        { Unpaired: true } => [$"not paired with this machine: {pair}"],
        _ => [WatchtowerLine(info.Watchtower, now), .. LabelLines(info)],
    };

    /// <summary>
    /// What the node at <paramref name="endpoint"/> says it is (<c>GET /api/v1/node</c>), asked with <paramref name="timeout"/> and with what is held for it; null when it does not answer.
    /// One that does not let this machine in says only its open part (<see cref="NodeInfo.Unpaired"/>).
    /// </summary>
    public static async Task<NodeInfo?> InfoAsync(string endpoint, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!NodeClient.IsEndpoint(endpoint, out var target, out var name))
        {
            return null;
        }
        var held = Held();
        using var remote = held.At(target, name) is { } own ? held.Connect(target, new HeldLookup(own.Name, own.Token)) : NodeClient.Remote(target);
        return await InfoAsync(remote, timeout, cancellationToken);
    }

    /// <summary>What the node of <paramref name="remote"/> says it is, asked with <paramref name="timeout"/>; null when it does not answer.</summary>
    internal static async Task<NodeInfo?> InfoAsync(NodeClient remote, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            return await remote.GetNodeAsync(limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The labels and taints lines <c>pilot nodes</c> prints under a node (#255): each its texts, or <c>none</c>; an older node, which says neither, is said so.</summary>
    public static string[] LabelLines(NodeInfo? info) => info is null ? [] : info.Labels is null && info.Taints is null
        ? ["labels: not said (an older node)", "taints: not said (an older node)"]
        : [$"labels: {(info.Labels is { Length: > 0 } labels ? string.Join(' ', labels) : "none")}", $"taints: {(info.Taints is { Length: > 0 } taints ? string.Join(' ', taints) : "none")}"];

    /// <summary>A node's watchtower for <c>pilot nodes</c>, the churning mark after it.</summary>
    public static string WatchtowerLine(WatchtowerHealth? health, DateTimeOffset now) =>
        WatchtowerWords.Line(health, now) is { } line ? line + (health is { Churning: true } ? "  " + WatchtowerWords.ChurningMark : "") : "no watchtower kept";

    /// <summary>
    /// The nodes announcing themselves on the LAN within <paramref name="listen"/>: LAN.Lib's beacon, listened to and never
    /// sent. With <paramref name="enough"/>, it returns as soon as the nodes heard satisfy it.
    /// </summary>
    public static async Task<IReadOnlyList<LanPeer>> DiscoverAsync(TimeSpan listen, CancellationToken cancellationToken, Func<IReadOnlyList<LanPeer>, bool>? enough = null, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var options = new LanDiscoveryOptions { Announce = false, Listen = true };
        await using var transport = LanTransports.Create(options.DiscoveryPort);
        using var discovery = new LanDiscovery(transport, time, options, LanIdentity.Create(null));
        await discovery.StartAsync(cancellationToken);
        var started = time.GetTimestamp();
        while (time.GetElapsedTime(started) < listen)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), time, cancellationToken);
            if (enough is not null && enough(discovery.PeersOf(NodeWire.LanService)))
            {
                break;
            }
        }
        return discovery.PeersOf(NodeWire.LanService);
    }
}
