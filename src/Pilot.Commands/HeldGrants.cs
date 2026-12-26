using System.Collections.Concurrent;
using System.Text.Json;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>What <see cref="HeldGrants.FindAsync(string, CancellationToken)"/> found for an address: the node's machine name when known, and the token held for it.</summary>
public sealed record HeldLookup(string? Name, string? Token);

/// <summary>
/// The grants this user holds for nodes on the LAN (<c>client-grants.json</c>), kept by the node's machine name (its
/// <c>MachinePrefix</c>, <c>SE1</c>) with the last address it answered at as a hint: a node that changes network keeps its grant.
/// An address is looked up by its hint first, and otherwise by asking the node there what it is called
/// (<c>GET /api/v1/node</c>, which says that much without a grant). A node this machine was paired with is held here too (<see cref="PairedNode"/>), and is reached encrypted. The old file, <c>host:port: token</c>, is read as it stands, and an entry of it is
/// re-keyed by name the first time its address answers. As an <see cref="ILanHeldTokens"/> it is what <see cref="LanAsk"/> saves through.
/// </summary>
public sealed class HeldGrants(string path) : ILanHeldTokens
{
    /// <summary>How long a node has to say its name before the address counts as not answering.</summary>
    public static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    // address -> machine name, for the process: a lookup does not cost a request on every call. Internal for a test, whose node may be on no network.
    internal static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    private readonly HeldGrantFile _file = new(path);

    /// <summary>Forgets the names learnt from the nodes this process asked (a test's, after it moved a node).</summary>
    internal static void ForgetNames() => Names.Clear();

    // The paired entry of the node asked for by this name, or null.
    private static HeldGrant? PairedAs(IReadOnlyList<HeldGrant> entries, string? name) =>
        name is null ? null : entries.FirstOrDefault(e => Same(e.Name, name) && e.Paired);

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The file these are kept in.</summary>
    public string FilePath => _file.Path;

    /// <summary>Every entry held.</summary>
    public IReadOnlyList<HeldGrant> Entries => _file.Read();

    /// <summary>The entries whose tokens are out of use (<see cref="HeldGrantFile"/>): the windows watch their nodes and offer to pair.</summary>
    public IReadOnlyList<HeldGrant> OutOfUse => _file.ReadOutOfUse();

    /// <summary>The entry held under <paramref name="name"/> (compared without regard to case), or null.</summary>
    public HeldGrant? ByName(string name) => _file.Read().FirstOrDefault(e => Same(e.Name, name));

    /// <summary>The paired entry of the node whose host is called <paramref name="host"/>, or whose whole announced name that is (<c>SE1 DESKTOP-…</c>), or null.</summary>
    public HeldGrant? ByHost(string host) => _file.Read().FirstOrDefault(e => e.Paired && e.Host is { } own && (Same(own, host) || Same($"{e.Name} {own}", host)));

    /// <summary>This machine's key, for the nodes held here that it was paired with.</summary>
    public DeviceKeys Keys => DeviceKeys.Beside(_file.Path);

    /// <summary>The token whose hint (or, in an old file, key) is <paramref name="endpoint"/>: no request is made.</summary>
    public string? TokenFor(string endpoint) => At(endpoint)?.Token;

    /// <summary>
    /// The entry whose hint (or, in an old file, key) is <paramref name="endpoint"/>, or null: no request is made. With the <paramref name="name"/> the node
    /// was asked for by, a paired entry of that name is the one, whatever the hints say and whatever answers there.
    /// </summary>
    public HeldGrant? At(string endpoint, string? name = null)
    {
        var entries = _file.Read();
        return PairedAs(entries, name) ?? AtAddress(entries, endpoint);
    }

    /// <summary>A client of the node at <paramref name="endpoint"/> with what was <paramref name="found"/> for it: encrypted when the two were paired, else plain with its token, if any.</summary>
    public NodeClient Connect(string endpoint, HeldLookup found) => _file.Connect(endpoint, found.Token, found.Name);

    /// <summary>A client of the node <paramref name="held"/> is of, at the address it last answered at.</summary>
    public NodeClient Connect(HeldGrant held) => _file.Connect(held.Address, held.Token, held.Name);

    private static HeldGrant? AtAddress(IReadOnlyList<HeldGrant> entries, string endpoint) =>
        entries.FirstOrDefault(e => e.Name is not null && Same(e.Address, endpoint)) ?? entries.FirstOrDefault(e => e.Name is null && Same(e.Address, endpoint));

    /// <summary>The hint of every entry, lower-cased and in ordinal order.</summary>
    public IReadOnlyList<string> Endpoints => [.. _file.Read().Where(e => e.Address.Length > 0).Select(e => e.Address).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>
    /// Keeps <paramref name="token"/> for the node at <paramref name="endpoint"/> whose name is not known here: over the entry whose hint it is,
    /// else as an old address-keyed one, which the first lookup that can ask the node re-keys by name. <c>pilot connect</c> saves by name (<see cref="SaveNamed"/>).
    /// </summary>
    public void Save(string endpoint, string token) => _file.Update(entries =>
    {
        var address = endpoint.ToLowerInvariant();
        var at = AtAddress(entries, address);
        if (at is not null)
        {
            entries[entries.IndexOf(at)] = at with { Token = token };
        }
        else
        {
            entries.Add(new HeldGrant(null, address, token));
        }
        return true;
    });

    /// <summary>
    /// Keeps <paramref name="token"/> for the node called <paramref name="name"/>, last answering at <paramref name="endpoint"/>, over any entry of that
    /// name whatever its address was, and over an old entry of that address: one entry per node.
    /// </summary>
    public void SaveNamed(string name, string endpoint, string token) => _file.Update(entries => Keep(entries, name, endpoint, token, host: null));

    /// <summary>
    /// Keeps <paramref name="pairing"/> (<see cref="PairedNode.Held"/>) as <see cref="SaveNamed"/> keeps a token. The token held for that node until now, which is not sent
    /// any more, or was out of use already (<see cref="HeldGrantFile"/>), or null when there was none.
    /// </summary>
    public string? SavePaired(string name, string endpoint, string pairing, string? host = null)
    {
        string? before = null;
        _file.Update((entries, outOfUse) =>
        {
            var held = Of(entries) ?? Of(outOfUse);
            before = held is { Paired: false } ? held.Token : null;
            outOfUse.RemoveAll(e => e == held);
            // A machine has one name. One that was given another has it from now on.
            if (PairedNode.TryRead(pairing, out var peer))
            {
                entries.RemoveAll(e => IsOf(e, peer) && !Same(e.Name, name));
            }
            return Keep(entries, name, endpoint, pairing, host);
        });
        return before;

        HeldGrant? Of(List<HeldGrant> of) => of.FirstOrDefault(e => Same(e.Name, name)) ?? of.FirstOrDefault(e => e.Name is null && Same(e.Address, endpoint));
    }

    private static bool Keep(List<HeldGrant> entries, string name, string endpoint, string token, string? host)
    {
        var address = endpoint.ToLowerInvariant();
        entries.RemoveAll(e => Same(e.Name, name) || (e.Name is null && Same(e.Address, address)));
        // The machine that had this address before is found by its name from now on: what is held for it must not be sent to this one.
        for (var i = 0; i < entries.Count; i++)
        {
            if (address.Length > 0 && Same(entries[i].Address, address))
            {
                var other = entries[i];
                // An old entry with no name is nothing without its address; a token at a forward is still its node's.
                entries[i] = other with { Address = "", Forwarded = !other.Paired && NodeClient.IsLoopback(other.Address) };
            }
            // A host is one node's: the one paired last.
            if (Same(entries[i].Host, host))
            {
                entries[i] = entries[i] with { Host = null };
            }
        }
        entries.Add(new HeldGrant(name, address, token) { Host = host });
        return true;
    }

    /// <summary>Drops the entry named or addressed <paramref name="key"/>, in use or not; false when none was held.</summary>
    public bool Forget(string key)
    {
        var dropped = false;
        _file.Update((entries, outOfUse) =>
        {
            bool Matches(HeldGrant e) => Same(e.Name, key) || Same(e.Address, key);
            dropped = entries.RemoveAll(Matches) + outOfUse.RemoveAll(Matches) > 0;
            return dropped;
        });
        return dropped;
    }

    /// <summary>Whether <paramref name="held"/> is the pairing with the machine that has the key <paramref name="peer"/>.</summary>
    public static bool IsOf(HeldGrant held, LanPeerKey peer) => PairedNode.TryRead(held.Token, out var key) && key == peer;

    /// <summary>
    /// Whether <paramref name="name"/> is held for another machine than the one with the key <paramref name="peer"/>. What is held is found by its name, so once that one is paired under it the other
    /// is commanded from here no more.
    /// </summary>
    public bool IsAnothers(string name, LanPeerKey peer) => ByName(name) is { Paired: true } before && !IsOf(before, peer);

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

    /// <summary>A store for <see cref="LanAsk"/> that keeps what it is given under <paramref name="name"/>, the node's machine name, whatever address it is saved at.</summary>
    public ILanHeldTokens Named(string name) => new NamedStore(this, name);

    private sealed class NamedStore(HeldGrants grants, string name) : ILanHeldTokens
    {
        public string? TokenFor(string endpoint) => grants.ByName(name)?.Token;

        public IReadOnlyList<string> Endpoints => grants.Endpoints;

        public void Save(string endpoint, string token) => grants.SaveNamed(name, endpoint, token);

        public bool Forget(string endpoint) => grants.Forget(name);
    }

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
    /// The grant to send the node at <paramref name="endpoint"/>. An address that is an entry's hint is that entry's; otherwise the node is asked its name
    /// and the entry of that name is found, its hint updated to this address; an old address-keyed entry is re-keyed by name the same way. A node that does not
    /// answer leaves the file as it is (an old entry is still sent its token). Never another entry's token. Any machine can say that it is called
    /// <c>SE1</c>, so the address of a paired one is kept only once it has proved its key there, and a token, which is good at an SSH forward's end on this machine
    /// only, neither goes to another address nor takes it as its hint.
    /// </summary>
    public Task<HeldLookup> FindAsync(string endpoint, CancellationToken cancellationToken) => FindAsync(endpoint, null, cancellationToken);

    /// <summary><see cref="FindAsync(string, CancellationToken)"/> for a node asked for by <paramref name="name"/> and found at <paramref name="endpoint"/>: paired, it is that pairing there.</summary>
    public async Task<HeldLookup> FindAsync(string endpoint, string? name, CancellationToken cancellationToken)
    {
        var address = endpoint.ToLowerInvariant();
        var entries = _file.Read();
        if (PairedAs(entries, name) is { } asked)
        {
            // The pairing goes with the name whatever answers there; the address becomes the hint only once it has proved its key.
            if (!Same(asked.Address, address) && await ProvesItselfAsync(address, asked, cancellationToken).ConfigureAwait(false))
            {
                KeepProved(asked, address);
            }
            return new HeldLookup(asked.Name, asked.Token);
        }
        var at = AtAddress(entries, address);
        if (at is { Name: not null })
        {
            return new HeldLookup(at.Name, at.Token);
        }
        var said = await NameAtAsync(address, cancellationToken).ConfigureAwait(false);
        if (said is null)
        {
            return new HeldLookup(null, at?.Token);
        }
        if (entries.FirstOrDefault(e => Same(e.Name, said)) is { Paired: true } paired && !await ProvesItselfAsync(address, paired, cancellationToken).ConfigureAwait(false))
        {
            return new HeldLookup(paired.Name, paired.Token);
        }
        if (entries.FirstOrDefault(e => Same(e.Name, said)) is { } named && !named.GoesTo(address))
        {
            return new HeldLookup(said, null);
        }
        HeldGrant? found = null;
        _file.Update(current =>
        {
            var legacy = current.FirstOrDefault(e => e.Name is null && Same(e.Address, address));
            found = current.FirstOrDefault(e => Same(e.Name, said));
            if ((found ?? legacy) is not { } existing)
            {
                return false;
            }
            // The entry of this name is the one kept; an old entry of this address is the same node's, so it goes, or becomes the named one.
            var kept = existing with { Name = said, Address = address };
            current.RemoveAll(e => Same(e.Name, said) || (e.Name is null && Same(e.Address, address)));
            current.Add(kept);
            found = kept;
            return true;
        });
        return new HeldLookup(said, found?.Token);
    }

    /// <summary>
    /// Makes <paramref name="address"/> the hint of <paramref name="proved"/>, a paired node that proved its key there, as long as that entry is still the one held:
    /// proving takes seconds, and a pairing made or forgotten meanwhile is not written over or brought back.
    /// </summary>
    internal void KeepProved(HeldGrant proved, string address) => _file.Update(current =>
        current.Any(e => Same(e.Name, proved.Name) && e.Token == proved.Token) && Keep(current, proved.Key, address, proved.Token, proved.Host));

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
