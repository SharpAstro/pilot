using System.Collections.Concurrent;
using System.Net;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>A node the dashboard heard announce itself on the LAN: where to reach it, and what it calls itself in full (<see cref="Pilot.Commands.NodeTargets.AnnouncedAs"/>), which is shown by <see cref="MachinePrefixes.Shown"/> only.</summary>
internal sealed record LanNode(string Endpoint, string Name, string? Machine = null);

/// <summary>
/// The dashboard's eye on the LAN, so nothing it waits for is invisible: it listens for the nodes' beacon (LAN.Lib,
/// listen-only, never announcing itself) from the moment it starts, and keeps the pairings that still wait for a
/// person. Both hosts run one (the GUI's window, pilot-tui) and show <see cref="Line"/>, as tianwen
/// shows "Discovering…" while it looks.
/// </summary>
internal sealed class LanWatch : IAsyncDisposable
{
    /// <summary>How long a look with nothing heard reads as "discovering" before it says none answered yet.</summary>
    public static readonly TimeSpan DiscoveringFor = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _asking = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IReadOnlyList<LanNode>> _peers;
    private readonly Func<IReadOnlyList<LanPeer>> _heard;
    private readonly Func<string?> _degradation;
    private readonly IAsyncDisposable? _owned;

    private LanWatch(Func<IReadOnlyList<LanNode>> peers, Func<IReadOnlyList<LanPeer>> heard, Func<string?> degradation, DateTimeOffset startedAt, IAsyncDisposable? owned)
    {
        _peers = peers;
        _heard = heard;
        _degradation = degradation;
        StartedAt = startedAt;
        _owned = owned;
    }

    /// <summary>When it began listening.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>Starts listening for nodes; one that cannot (the discovery port taken) still answers, as unavailable.</summary>
    public static async Task<LanWatch> StartAsync(CancellationToken cancellationToken)
    {
        var options = new LanDiscoveryOptions { Announce = false, Listen = true };
        var transport = Pilot.Commands.LanTransports.Create(options.DiscoveryPort);
        var discovery = new LanDiscovery(transport, TimeProvider.System, options, LanIdentity.Create(null));
        await discovery.StartAsync(cancellationToken);
        return new LanWatch(
            () => [.. discovery.PeersOf(NodeWire.LanService).Select(p => new LanNode(p.EndPoint.ToString(), Pilot.Commands.NodeTargets.AnnouncedAs(p), Pilot.Commands.NodeTargets.AnnouncedName(p)))],
            () => discovery.PeersOf(NodeWire.LanService),
            () => discovery.Degradation,
            DateTimeOffset.UtcNow,
            new Owned(discovery, transport));
    }

    /// <summary>A watch over given peers, for a test or a host with its own discovery.</summary>
    public static LanWatch Over(Func<IReadOnlyList<LanNode>> peers, DateTimeOffset startedAt, Func<string?>? degradation = null) =>
        new(peers, () => [], degradation ?? (() => null), startedAt, owned: null);

    /// <summary>The nodes heard now.</summary>
    public IReadOnlyList<LanNode> Nodes => _peers();

    /// <summary>
    /// Where a window's connections to paired machines hear of them (<see cref="Pilot.Commands.Whereabouts"/>): from <paramref name="watch"/>, which listens as long as the window is open, and until there is one by a listening of their own.
    /// </summary>
    public static Pilot.Commands.NodeTargets.PeerDiscovery Heard(Func<LanWatch?> watch) =>
        (listen, cancellationToken, enough) => watch() is { } lan ? Task.FromResult(lan._heard()) : Pilot.Commands.NodeTargets.DiscoverAsync(listen, cancellationToken, enough);

    /// <summary>A pairing with the node at <paramref name="endpoint"/> was asked for, and runs until its codes are typed.</summary>
    public void Asking(string endpoint, DateTimeOffset at) => _asking[endpoint] = at;

    /// <summary>The pairing with the node at <paramref name="endpoint"/> is over, whatever came of it.</summary>
    public void Answered(string endpoint) => _asking.TryRemove(endpoint, out _);

    /// <summary>
    /// The LAN in a line: discovering, the nodes heard, or why it cannot listen; and every pairing that still waits, with how
    /// long: <c>LAN: discovering… (4 s)</c>, <c>LAN: 1 node · pairing with 172.27.11.241:47731 (45 s)</c>.
    /// </summary>
    /// <summary>
    /// Nothing to say beyond the nodes heard, which the header's node pills and the Fleet page show already: no pairing waits,
    /// discovery works, and it heard some.
    /// </summary>
    public bool Quiet => _asking.IsEmpty && _degradation() is not { Length: > 0 } && Nodes.Count > 0;

    public string Line(DateTimeOffset now)
    {
        var nodes = Nodes;
        var looking = _degradation() is { Length: > 0 } why
            ? $"LAN: discovery unavailable ({why})"
            : nodes.Count > 0 ? $"LAN: {nodes.Count} {(nodes.Count == 1 ? "node" : "nodes")}"
            : now - StartedAt < DiscoveringFor ? $"LAN: discovering… ({Seconds(now - StartedAt)})"
            : "LAN: no node announced itself yet (still listening)";
        var waiting = _asking.OrderBy(a => a.Value).Select(a => $"pairing with {a.Key} ({Seconds(now - a.Value)})");
        return string.Join(" · ", waiting.Prepend(looking));
    }

    private static string Seconds(TimeSpan span) => span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds}s" : $"{Math.Max(0, (int)span.TotalSeconds)} s";

    public async ValueTask DisposeAsync()
    {
        if (_owned is not null)
        {
            await _owned.DisposeAsync();
        }
    }

    private sealed class Owned(LanDiscovery discovery, ILanTransport transport) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            discovery.Dispose();
            await transport.DisposeAsync();
        }
    }
}
