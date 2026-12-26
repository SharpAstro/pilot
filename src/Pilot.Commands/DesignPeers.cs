using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>A node this CLI can ask about a design (#1502): its name as the person knows it (<c>DE1</c>) and how to reach it.</summary>
/// <param name="Name">The node's name, as the grant is held under it, else its address.</param>
/// <param name="Connect">Opens a client to the node; the caller disposes it.</param>
public sealed record DesignPeer(string Name, Func<NodeClient> Connect);

/// <summary>The nodes a design may be asked of when this one does not hold it: the other nodes this CLI holds a grant for, which <c>--node</c> reaches as well.</summary>
public delegate Task<IReadOnlyList<DesignPeer>> DesignPeerSource(CancellationToken cancellationToken);

/// <summary>Where <c>pilot design show &lt;TIA-DSN3&gt;</c> looks beyond its own node (#1502).</summary>
public static class DesignPeers
{
    /// <summary>How long one peer has to answer before it counts as not answering.</summary>
    public static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(8);

    /// <summary>The nodes the client's grant file holds an entry for (<see cref="NodeTargets.TokenFile"/>), each reached wherever it is (<see cref="Whereabouts"/>).</summary>
    public static Task<IReadOnlyList<DesignPeer>> Held(CancellationToken cancellationToken)
    {
        var held = NodeTargets.Held();
        var whereabouts = Whereabouts.Of(held);
        IReadOnlyList<DesignPeer> peers = [.. held.Entries.Where(e => e.Paired || e.Address.Length > 0)
            .Select(e => new DesignPeer(e.Key, () => whereabouts.Connect(e)))];
        return Task.FromResult(peers);
    }

    /// <summary>Whether a refusal is the node saying it does not hold the design, as against a node that failed some other way.</summary>
    public static bool IsNotHeld(string? error) => error is not null && error.Contains("There is no design", StringComparison.Ordinal);
}
