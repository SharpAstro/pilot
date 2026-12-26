using System.Collections.Concurrent;
using System.Text.Json;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>What <see cref="HeldGrants.FindAsync(string, CancellationToken)"/> found for an address: the node's machine name when known, and the pairing with it (<see cref="HeldGrant.Token"/>).</summary>
public sealed record HeldLookup(string? Name, string? Token);

/// <summary>
/// The nodes this user is paired with (<c>client-grants.json</c>, <see cref="PairedNode"/>), kept by the node's machine name (its
/// <c>MachinePrefix</c>, <c>SE1</c>) with the last address it answered at as a hint: a node that changes network keeps its pairing.
/// An address is looked up by its hint first, and otherwise by asking the node there what it is called
/// (<c>GET /api/v1/node</c>, which says that much without a grant). One over SSH is held at its forward on this machine.
/// </summary>
public sealed class HeldGrants(string path)
{
    /// <summary>How long a node has to say its name before the address counts as not answering.</summary>
    public static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    // address -> machine name, for the process: a lookup does not cost a request on every call. Internal for a test, whose node may be on no network.
    internal static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    private readonly HeldGrantFile _file = new(path);

    /// <summary>Forgets the names learnt from the nodes this process asked (a test's, after it moved a node).</summary>
    internal static void ForgetNames() => Names.Clear();

    // The entry of the node asked for by this name, or null.
    private static HeldGrant? PairedAs(IReadOnlyList<HeldGrant> entries, string? name) =>
        name is null ? null : entries.FirstOrDefault(e => Same(e.Name, name));

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The file these are kept in.</summary>
    public string FilePath => _file.Path;

    /// <summary>Every entry held.</summary>
    public IReadOnlyList<HeldGrant> Entries => _file.Read();

    /// <summary>The entry held under <paramref name="name"/> (compared without regard to case), or null.</summary>
    public HeldGrant? ByName(string name) => _file.Read().FirstOrDefault(e => Same(e.Name, name));

    /// <summary>The entry of the node whose host is called <paramref name="host"/>, or whose whole announced name that is (<c>SE1 DESKTOP-…</c>), or null.</summary>
    public HeldGrant? ByHost(string host) => _file.Read().FirstOrDefault(e => e.Host is { } own && (Same(own, host) || Same($"{e.Name} {own}", host)));

    /// <summary>This machine's key, which the nodes held here know it by.</summary>
    public DeviceKeys Keys => DeviceKeys.Beside(_file.Path);

    /// <summary>
    /// The entry whose hint is <paramref name="endpoint"/>, or null: no request is made. With the <paramref name="name"/> the node
    /// was asked for by, the entry of that name is the one, whatever the hints say and whatever answers there.
    /// </summary>
    public HeldGrant? At(string endpoint, string? name = null)
    {
        var entries = _file.Read();
        return PairedAs(entries, name) ?? AtAddress(entries, endpoint);
    }

    /// <summary>A client of the node at <paramref name="endpoint"/> with what was <paramref name="found"/> for it: encrypted when the two were paired, and else one that it is only asked with who it is, and to pair.</summary>
    public NodeClient Connect(string endpoint, HeldLookup found) => _file.Connect(endpoint, found.Token, found.Name);

    /// <summary>A client of the node <paramref name="held"/> is of, at the address it last answered at.</summary>
    public NodeClient Connect(HeldGrant held) => _file.Connect(held.Address, held.Token, held.Name);

    private static HeldGrant? AtAddress(IReadOnlyList<HeldGrant> entries, string endpoint) => entries.FirstOrDefault(e => Same(e.Address, endpoint));

    /// <summary>
    /// Keeps <paramref name="pairing"/> (<see cref="PairedNode.Held"/>) for the node called <paramref name="name"/>, last answering at <paramref name="endpoint"/>, over any entry of that
    /// name whatever its address was: one entry per node.
    /// </summary>
    public void SavePaired(string name, string endpoint, string pairing, string? host = null) => _file.Update(entries =>
    {
        // A machine has one name. One that was given another has it from now on.
        if (PairedNode.TryRead(pairing, out var peer))
        {
            entries.RemoveAll(e => IsOf(e, peer) && !Same(e.Name, name));
        }
        return Keep(entries, name, endpoint, pairing, host);
    });

    private static bool Keep(List<HeldGrant> entries, string name, string endpoint, string pairing, string? host, string before = "")
    {
        var address = endpoint.ToLowerInvariant();
        entries.RemoveAll(e => Same(e.Name, name));
        // An address is the machine's that was proved there last. One that had it is looked for where it was before that, and else where it is announced: what is held for it must not be sent to this one, and no two have one address.
        for (var i = 0; i < entries.Count; i++)
        {
            if (address.Length > 0 && (Same(entries[i].Address, address) || Same(entries[i].Before, address)))
            {
                entries[i] = Same(entries[i].Before, address) ? entries[i] with { Before = "" } : entries[i] with { Address = entries[i].Before, Before = "" };
            }
            // A host is one node's: the one paired last.
            if (Same(entries[i].Host, host))
            {
                entries[i] = entries[i] with { Host = null };
            }
        }
        entries.Add(new HeldGrant(name, address, pairing) { Host = host, Before = before });
        return true;
    }

    /// <summary>Drops the entry named or addressed <paramref name="key"/>; false when none was held.</summary>
    public bool Forget(string key)
    {
        var dropped = false;
        _file.Update(entries => dropped = entries.RemoveAll(e => Same(e.Name, key) || Same(e.Address, key)) > 0);
        return dropped;
    }

    /// <summary>Whether <paramref name="held"/> is the pairing with the machine that has the key <paramref name="peer"/>.</summary>
    public static bool IsOf(HeldGrant held, LanPeerKey peer) => PairedNode.TryRead(held.Token, out var key) && key == peer;

    /// <summary>
    /// Whether <paramref name="name"/> is held for another machine than the one with the key <paramref name="peer"/>. What is held is found by its name, so once that one is paired under it the other
    /// is commanded from here no more.
    /// </summary>
    public bool IsAnothers(string name, LanPeerKey peer) => ByName(name) is { } before && !IsOf(before, peer);

    /// <summary>What becomes of the machine whose name another one takes, when it is in the fleet.</summary>
    public const string LeavesTheFleet = "leaves the fleet";

    /// <summary><see cref="LeavesTheFleet"/>, when it is in no fleet with this machine, which commands it.</summary>
    public const string IsCommandedNoMore = "this machine then commands no more";

    /// <summary><see cref="LeavesTheFleet"/>, when it is in no fleet with this machine and may command it.</summary>
    public const string CommandsNoMore = "then commands this machine no more";

    /// <summary>What a person is told before their yes to a pairing with <paramref name="name"/>, when that name is another machine's here (<see cref="IsAnothers"/>).</summary>
    /// <param name="goes">What becomes of that one: <see cref="LeavesTheFleet"/>, <see cref="IsCommandedNoMore"/> or <see cref="CommandsNoMore"/>.</param>
    /// <param name="along">The machines that leave the fleet with that one, as it had brought them in.</param>
    public static string TakesPlace(string name, string goes, params string[] along) => $"This one takes the place of the {name} that is paired here now, which {goes}"
        + (along is [.. var some, var last] ? $", and so {(some is [] ? "does" : "do")} {(some is [] ? "" : $"{string.Join(", ", some)} and ")}{last}, which it had brought in" : "") + $". That is right when {name} was set up anew. "
        + "When they are two machines, say no, and give one of them another name first (pilot settings set machine).";

    /// <summary>Holds the machine with the key <paramref name="peer"/> under <paramref name="name"/> from now on, as it calls itself; false when none is held, or another is under that name.</summary>
    public bool Rename(LanPeerKey peer, string name)
    {
        var renamed = false;
        _file.Update(entries =>
        {
            var at = entries.FindIndex(e => IsOf(e, peer));
            renamed = at >= 0 && !entries.Any(e => Same(e.Name, name));
            if (renamed)
            {
                entries[at] = entries[at] with { Name = name };
            }
            return renamed;
        });
        return renamed;
    }

    /// <summary>Drops the pairing with the machine that has the key <paramref name="peer"/>, whatever it is called here; false when none was held.</summary>
    public bool ForgetPeer(LanPeerKey peer)
    {
        var dropped = false;
        _file.Update(entries => dropped = entries.RemoveAll(e => IsOf(e, peer)) > 0);
        return dropped;
    }

    /// <summary>Every entry held, or null when the file cannot be opened just now (<see cref="HeldGrantFile.ReadOrNull"/>).</summary>
    public IReadOnlyList<HeldGrant>? EntriesOrNull() => _file.ReadOrNull();

    /// <summary>What the node that said <paramref name="info"/> calls itself (<see cref="MachinePrefixes"/>), whatever it is held under here; null when it gave no name of that form.</summary>
    public static string? NameOf(NodeInfo info) => MachinePrefixes.Normalise(info.CallsItself ?? info.MachinePrefix);

    /// <summary>
    /// What the node at <paramref name="endpoint"/> is called, from <c>GET /api/v1/node</c> (it says that much without a grant); null when it does not answer in
    /// <see cref="AskTimeout"/>. Kept for the process once heard.
    /// </summary>
    public static async Task<string?> NameAtAsync(string endpoint, CancellationToken cancellationToken)
    {
        if (Names.TryGetValue(endpoint, out var known))
        {
            return known;
        }
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(AskTimeout);
            using var client = NodeClient.Remote(endpoint);
            if (NameOf(await client.GetNodeAsync(limit.Token).ConfigureAwait(false)) is not { } name)
            {
                return null;
            }
            Names[endpoint] = name;
            return name;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// What is held for the node at <paramref name="endpoint"/>. An address that is an entry's hint is that entry's; otherwise the node is asked its name
    /// and the entry of that name is found. Any machine can say that it is called <c>SE1</c>, so the address becomes the entry's hint only once the node has proved its key there.
    /// </summary>
    public Task<HeldLookup> FindAsync(string endpoint, CancellationToken cancellationToken) => FindAsync(endpoint, null, cancellationToken);

    /// <summary><see cref="FindAsync(string, CancellationToken)"/> for a node asked for by <paramref name="name"/> and found at <paramref name="endpoint"/>: when one is held under that name, it is that one there.</summary>
    public async Task<HeldLookup> FindAsync(string endpoint, string? name, CancellationToken cancellationToken)
    {
        var address = endpoint.ToLowerInvariant();
        var entries = _file.Read();
        if (PairedAs(entries, name) is { } asked)
        {
            // The pairing goes with the name whatever answers there; the address becomes the hint only once it has proved its key.
            if (!Same(asked.Address, address) && !IsForward(address) && await ProvesItselfAsync(address, asked, cancellationToken).ConfigureAwait(false))
            {
                KeepProved(asked, address);
            }
            return new HeldLookup(asked.Name, asked.Token);
        }
        if (AtAddress(entries, address) is { } at)
        {
            return new HeldLookup(at.Name, at.Token);
        }
        var said = await NameAtAsync(address, cancellationToken).ConfigureAwait(false);
        if (PairedAs(entries, said) is not { } named)
        {
            return new HeldLookup(said, null);
        }
        if (!IsForward(address) && await ProvesItselfAsync(address, named, cancellationToken).ConfigureAwait(false))
        {
            KeepProved(named, address);
        }
        return new HeldLookup(named.Name, named.Token);
    }

    // Whether an SSH forward starts there. It is on record by itself (Whereabouts), and starts on this machine: what is kept is where the other machine is.
    private bool IsForward(string address) => SshNodeFile.In(Path.GetDirectoryName(Path.GetFullPath(_file.Path)) ?? NodeSocket.DefaultDataFolder).AtForward(address) is not null;

    /// <summary>
    /// Makes <paramref name="address"/> the hint of <paramref name="proved"/>, a paired node that proved its key there, as long as that pairing is still the one held:
    /// proving takes seconds, and a pairing made or forgotten meanwhile is not written over or brought back. The file is written only when the node was somewhere else before, and where that was stays
    /// on record beside it (<see cref="HeldGrant.Before"/>).
    /// </summary>
    internal void KeepProved(HeldGrant proved, string address) => _file.Update(current =>
        current.FirstOrDefault(e => e.Token == proved.Token) is { } now && !Same(now.Address, address)
        && Keep(current, now.Name, address, now.Token, now.Host, Same(now.Before, address) ? "" : now.Before is { Length: > 0 } before ? before : now.Address));

    private async Task<bool> ProvesItselfAsync(string address, HeldGrant paired, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(AskTimeout);
            using var client = _file.Connect(address, paired.Token, paired.Name);
            await client.GetNodeAsync(limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Whoever asked for this node makes the same connection next, and says why it is refused.
            return false;
        }
    }
}
