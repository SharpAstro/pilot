using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>
/// The fleet: machines that are paired both ways, each with one of the others at least. A person pairs a new one once, with any of them. That one tells the others
/// (<see cref="TellFleetAsync"/>), and each lets the new one command it, and commands it, on that word. So n machines take n - 1 pairings, and one that is taken out on any of them
/// (<see cref="RevokeAsync"/>) is out on all.
/// <para><b>Why a word is enough.</b> Two machines that command each other can each run anything on the other, so either could let a third one in there all along. What is
/// said comes from a machine that proves its key, over an encrypted connection.</para>
/// <para><b>Who is in it.</b> Two machines are of one fleet once each has the other as paired both ways and one has told the other so, which is how the pairings from before there was
/// a fleet come into it as well. A machine that is paired one way only is in none: it is told nothing, and its word is not taken.</para>
/// <para><b>What it is called.</b> A name leads to a machine: commands go by it, and so does a removal. So it is one machine's. A new machine comes in under the name it was paired by, and after that only it says what
/// it is called (<see cref="FleetWord.Called"/>), over the connection that proves which one it is, and never as another is called here (<see cref="GoesByAsync"/>).</para>
/// <para><b>The book and what is in force.</b> <see cref="FleetBook"/> says who is in the fleet, and this node grants and holds the same (<see cref="PutInForceAsync"/>). What a word changes is put in
/// force first and written into the book after it, so what is granted and held for a machine that the book has as taken out was given since, by a person.</para>
/// </summary>
public sealed partial class NodeLan
{
    /// <summary>More machines than one person has. A word with more is not taken whole.</summary>
    private const int MostMembers = 500;

    private readonly FleetBook _fleet = new(FleetBook.FileIn(options.DataFolder), logger);
    private readonly SemaphoreSlim _fleetGate = new(1, 1);
    private readonly Channel<bool> _fleetNews = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    // The machines that a person here said yes to a pairing both ways with, from just before they are granted until the book says that they are in: that counts over whatever the others
    // still say of them.
    private readonly ConcurrentDictionary<string, bool> _pairedNow = new(StringComparer.Ordinal);

    // Which machine said that it is called as another one is here, by its key and that name: this machine's person is told once.
    private readonly ConcurrentDictionary<string, bool> _clashes = new(StringComparer.Ordinal);

    /// <summary>Has an entry whenever there is something to tell the fleet (<see cref="FleetTalk"/>).</summary>
    internal ChannelReader<bool> FleetNews => _fleetNews.Reader;

    internal void TellFleetSoon() => _fleetNews.Writer.TryWrite(true);

    // This machine's key, which is what the others know it by; null when it was never paired, or cannot be read, and then it is in no fleet.
    private string? OwnKey()
    {
        try
        {
            return DeviceKeys.For(options.DataFolder).Read()?.Public.ToString();
        }
        catch (DeviceKeyException)
        {
            return null;
        }
    }

    // When something is said now of a machine of which something is known: later than that, whatever the clock said of the one who said it.
    private DateTimeOffset After(DateTimeOffset? known) => time.GetUtcNow() is var now && known >= now ? known.Value.AddTicks(1) : now;

    private static HeldGrant? HeldFor(LanPeerKey peer, IEnumerable<HeldGrant> entries) => entries.FirstOrDefault(e => e.Name is not null && HeldGrants.IsOf(e, peer));

    // Both halves of a pairing both ways are kept here. This machine is in a fleet from now on: another that has not heard of it may still say that it was taken out, and that was before.
    private async Task PairedNowAsync(CancellationToken cancellationToken)
    {
        if (OwnKey() is not { } own)
        {
            return;
        }
        await _fleetGate.WaitAsync(cancellationToken);
        try
        {
            _fleet.Keep(Me(own, After(_fleet.Of(own)?.At)));
        }
        finally
        {
            _fleetGate.Release();
        }
        TellFleetSoon();
    }

    private FleetMember Me(string own, DateTimeOffset at) =>
        new() { Key = own, Name = options.Machine, Host = Environment.MachineName, At = at, By = options.Machine };

    // Whether the machine with that key may command this node, and is commanded from here.
    private bool IsBothWays(LanPeerKey peer) => _grants.TryFind(peer, out _) && HeldFor(peer, new HeldGrants(_heldFile).Entries) is not null;

    /// <summary>
    /// Whether the machine with that key is in this one's fleet, by the book: who is in it is paired with this machine both ways (<see cref="PutInForceAsync"/>), so it may run anything here anyway, and its
    /// word is taken as this node's own read is (<see cref="IFleetPeer.InFleet"/>). The word of any other machine starts nothing here. While the book cannot be opened nobody is.
    /// </summary>
    public bool IsOfFleet(LanPeerKey peer)
    {
        try
        {
            return !GivesTokens && _fleet.IsIn(peer.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether a request comes from a machine of the fleet: one that proved its key on an encrypted connection (<see cref="SealedPeer"/>), and is in it by <see cref="IsOfFleet(LanPeerKey)"/>.</summary>
    public bool IsOfFleet(HttpContext context) => context.Features.Get<SealedPeer>() is { } peer && IsOfFleet(peer.Key);

    /// <summary>The other machines of the fleet, by name, but for those called <paramref name="but"/> and the one with the key <paramref name="key"/>; none when that cannot be read.</summary>
    private string[] FleetNames(string? but = null, string? key = null)
    {
        try
        {
            var own = OwnKey();
            return [.. _fleet.In.Where(m => m.Key != own && m.Key != key && !Same(m.Name, but)).Select(m => m.Name).Order(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// One round: each machine of the fleet, and each that is paired with this one both ways and may be of it now, is told what this node knows, and its answer is taken. One that was paired just now comes
    /// first: when this machine was taken out before, that one knows that it is back, and the others may not have heard.
    /// </summary>
    public async Task TellFleetAsync(IFleet fleet, CancellationToken cancellationToken)
    {
        // A node that is reached over SSH alone could not be told anything by the others.
        if (GivesTokens || OwnKey() is not { } own)
        {
            return;
        }
        await EnsureLoadedAsync(cancellationToken);
        await HealAsync(own, cancellationToken);
        var peers = new List<(IFleetPeer Peer, LanPeerKey Key, bool Known)>();
        foreach (var peer in fleet.Peers())
        {
            if (PairedNode.TryRead(peer.HeldAs, out var key) && _grants.TryFind(key, out _))
            {
                peers.Add((peer, key, _fleet.IsIn(key.ToString()) && !_pairedNow.ContainsKey(key.ToString())));
            }
        }
        foreach (var known in new[] { false, true })
        {
            await Task.WhenAll(peers.Where(p => p.Known == known).Select(p => TellAsync(p.Peer, p.Key, own, cancellationToken)));
        }
    }

    private async Task TellAsync(IFleetPeer peer, LanPeerKey key, string own, CancellationToken cancellationToken)
    {
        FleetWord? answer;
        try
        {
            answer = await peer.TellFleetAsync(Word(own), cancellationToken);
        }
        catch (Exception ex) when ((FleetAdmission.Unreachable(ex) || ex is JsonException) && !cancellationToken.IsCancellationRequested)
        {
            // It is told with the next round, or asks itself when it is back.
            return;
        }
        // None from a pilot that is too old for this, nor from a machine that has the pairing as one way only.
        if (answer is not null)
        {
            await TakeAsync(key, answer, NodeClient.IsLoopback(peer.Endpoint), own, cancellationToken);
        }
    }

    // What this node knows of the others. Of itself only what it is called: where it is, and that it is in the fleet, the others say.
    private FleetWord Word(string own)
    {
        var held = new HeldGrants(_heldFile).Entries;
        return new FleetWord
        {
            Called = options.Machine,
            Members = [.. _fleet.All.Where(m => m.Key != own).Select(m =>
                // Where it was reached last, and not where it was when it was paired.
                m.Out != true && LanPeerKey.TryParse(m.Key, out var peer) && HeldFor(peer, held) is { Address.Length: > 0 } now ? m with { Address = now.Address } : m)],
        };
    }

    /// <summary>
    /// <c>POST /api/v1/fleet</c>: another machine of the fleet, the one that proved <paramref name="peer"/>, says who is in it, and is told what this node knows. One that was taken out is told only
    /// that, so that it stops counting itself in.
    /// </summary>
    /// <param name="near">Whether it comes from this machine's own loopback.</param>
    /// <param name="read">Reads what it says, which is not looked at before it is known who says it.</param>
    public async Task<ResponseEnvelope<FleetWord>> AnswerFleetAsync(LanPeerKey? peer, bool near, Func<Task<FleetWord?>> read, CancellationToken cancellationToken)
    {
        if (peer is null || GivesTokens || OwnKey() is not { } own)
        {
            return ResponseEnvelope<FleetWord>.Fail("the machines of a fleet are paired, and say this over that connection", 409);
        }
        await EnsureLoadedAsync(cancellationToken);
        var known = _fleet.Of(peer.ToString());
        if (known is not { Out: not true } && !IsBothWays(peer))
        {
            return known is null ? ResponseEnvelope<FleetWord>.Fail("this node is not paired both ways with that machine", 409)
                : ResponseEnvelope<FleetWord>.Ok(new FleetWord { Members = [known] });
        }
        if (await read() is not { } word)
        {
            return ResponseEnvelope<FleetWord>.Fail("the body does not say who is in the fleet");
        }
        await TakeAsync(peer, word, near, own, cancellationToken);
        return ResponseEnvelope<FleetWord>.Ok(Word(own));
    }

    // Takes in what the machine with the key from says. It says so because it has this one as paired both ways, so when this one has it so too, it is in the fleet from here on.
    private async Task TakeAsync(LanPeerKey from, FleetWord word, bool near, string own, CancellationToken cancellationToken)
    {
        var changed = false;
        await _fleetGate.WaitAsync(cancellationToken);
        try
        {
            if (word.Members.FirstOrDefault(m => m.Key == own) is { Out: true } gone)
            {
                // What is no news was so before this machine was paired again, which that one has not heard.
                if (_fleet.IsNews(gone))
                {
                    await LeaveAsync(gone, cancellationToken);
                }
                return;
            }
            changed = await JoinAsync(from, own, cancellationToken);
            // A person may have taken it out while it answered.
            if (!_fleet.IsIn(from.ToString()))
            {
                return;
            }
            // Those that are out first: the name of one may be another's now.
            foreach (var told in word.Members.Take(MostMembers).OrderBy(m => m.Out != true))
            {
                if (!LanPeerKey.TryParse(told.Key, out var peer) || Sound(told) is not { } sound)
                {
                    logger?.LogWarning("fleet: what {From} says of {Name} cannot be read, and is not taken", _fleet.Of(from.ToString())?.Name, PlainText.Line(told.Name, 60));
                }
                else if (_fleet.IsNews(sound))
                {
                    changed = true;
                    await TakeAsync(sound, peer, near, own, cancellationToken);
                }
            }
            await GoesByAsync(from, MachinePrefixes.Normalise(word.Called), cancellationToken);
        }
        finally
        {
            _fleetGate.Release();
        }
        if (changed)
        {
            TellFleetSoon();
        }
    }

    // What was told, in the form this node keeps it in, or null: names are shown on cards, and what is held here is found by them.
    private static FleetMember? Sound(FleetMember told) =>
        MachinePrefixes.Normalise(told.Name) is { } name && MachinePrefixes.Normalise(told.By) is { } by && (told.Host is null || NodeTargets.IsHostName(told.Host)) && told.At.Year < 9000
            ? told with { Name = name, By = by } : null;

    /// <summary>
    /// Whether <paramref name="name"/> is what another machine is called here than the one with the key <paramref name="key"/>: this one, one of the fleet, or one that something is held for or that was paired. Not one that
    /// has a token, of which nobody knows whose it is.
    /// </summary>
    private bool IsAnothers(string name, LanPeerKey key)
    {
        // What the book has for this machine itself is the name it had when that was written.
        var own = OwnKey();
        return Same(name, options.Machine) || _fleet.In.Any(m => m.Key != key.ToString() && m.Key != own && Same(m.Name, name))
            || new HeldGrants(_heldFile).Entries.Any(e => Same(e.Name, name) && !HeldGrants.IsOf(e, key)) || IsCommander(name, key);
    }

    // Whether another machine than the one with the key but that may command this node, paired one way too, is called name.
    private bool IsCommander(string name, LanPeerKey? but) => _grants.All.Any(g => g.PeerKey is { } other && other != but && Same(NameOf(g), name));

    /// <summary>Whether a machine of the fleet, one that something is held for, or one that may command this node is called <paramref name="name"/>: this one may not be then.</summary>
    public async Task<bool> IsAnothersAsync(string name, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        return FleetNames().Any(n => Same(n, name)) || new HeldGrants(_heldFile).ByName(name) is not null || IsCommander(name, null);
    }

    // The machine with the key from, which is in the fleet, says that it is called name. It goes by that here from now on, unless another one does: then it keeps the name it has, and this machine's person is told.
    private async Task GoesByAsync(LanPeerKey from, string? name, CancellationToken cancellationToken)
    {
        if (name is null || _fleet.Of(from.ToString()) is not { Out: not true } member)
        {
            return;
        }
        var held = new HeldGrants(_heldFile);
        if (Same(member.Name, name) && Same(HeldFor(from, held.Entries)?.Name ?? name, name))
        {
            return;
        }
        if (IsAnothers(name, from))
        {
            if (_clashes.TryAdd($"{member.Key} {name}", true))
            {
                state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{member.Name} says that it is called {name}, as another machine is here",
                    $"It is {member.Name} on this machine as before, and {name} is still the other one. Give one of the two another name, on that machine: pilot settings set machine.");
            }
            return;
        }
        held.Rename(from, name);
        _fleet.Keep(member with { Name = name });
        await PutInForceAsync(member with { Name = name }, from, cancellationToken);
        if (!Same(member.Name, name))
        {
            logger?.LogInformation("fleet: {Name} is called {Now} now", member.Name, name);
            state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{member.Name} is called {name} now",
                $"The machine said so itself. Commands go there with --node {name}, and it is taken out of the fleet under that name.");
        }
    }

    private async Task TakeAsync(FleetMember told, LanPeerKey peer, bool near, string own, CancellationToken cancellationToken)
    {
        var known = _fleet.Of(told.Key);
        if (told.Key == own)
        {
            // When it came in, by the clock of the one that let it in.
            _fleet.Keep(told with { Address = "" });
        }
        else if (told.Out == true)
        {
            // What a person here said since stays in force, and the book has it as soon as that machine answers.
            if (!_pairedNow.ContainsKey(told.Key) && (await PutOutOfForceAsync(peer, cancellationToken) || known is { Out: not true }))
            {
                logger?.LogInformation("fleet: {Name} was taken out on {By}", told.Name, told.By);
                state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{told.Name} was taken out of the fleet on {told.By}",
                    $"It may no longer run commands on this machine, nor this one on it. To bring it back, pair it with any machine of the fleet ({PairItWays}).");
            }
            _fleet.Keep(told);
        }
        else
        {
            // Another machine's loopback is not this one's.
            var at = NodeClient.IsEndpoint(told.Address, out var address, out var name) && name is null && (near || !NodeClient.IsLoopback(address)) ? address : known?.Address ?? "";
            var member = told with { Address = at };
            if (known is { Out: not true })
            {
                // What it is called, and its computer, it says itself (GoesByAsync).
                member = member with { Name = known.Name, Host = known.Host };
            }
            var paired = IsBothWays(peer);
            var commanded = await PutInForceAsync(member, peer, cancellationToken);
            _fleet.Keep(member);
            // Nothing is new to this machine's person when the two were paired with each other already.
            if (known is not { Out: not true } && !paired)
            {
                logger?.LogInformation("fleet: {Name} is in it, paired on {By}", told.Name, told.By);
                state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{told.Name} joined the fleet, paired on {told.By}",
                    $"It may run any command here, as {told.Name}/…, " + (commanded ? $"and this machine any command on {told.Name}" : $"but this machine cannot command it, as another node is called {told.Name} here: give one of the two another name")
                    + ", until it is taken out of the fleet (pilot grants on any machine of it).");
            }
        }
    }

    private const string PairItWays = "pilot connect, or its row on the Fleet page";

    // The machine with the key peer is paired with this one both ways, which it knows too: it is in the fleet, and this machine with it. True when the book did not say so.
    private async Task<bool> JoinAsync(LanPeerKey peer, string own, CancellationToken cancellationToken)
    {
        var key = peer.ToString();
        if (_fleet.IsIn(key) && !_pairedNow.ContainsKey(key) || !_grants.TryFind(peer, out var grant) || HeldFor(peer, new HeldGrants(_heldFile).Entries) is not { Name: { } name } held)
        {
            return false;
        }
        _pairedNow.TryRemove(key, out _);
        // The one that had this name until now was set up anew, or a person gave the name to this one: what is held is found by it, so there is one of each.
        foreach (var before in _fleet.In.Where(m => m.Key != key && m.Key != own && Same(m.Name, name)).ToArray())
        {
            if (LanPeerKey.TryParse(before.Key, out var gone))
            {
                await PutOutOfForceAsync(gone, cancellationToken);
            }
            _fleet.Keep(before with { At = After(before.At), By = options.Machine, Out = true });
            logger?.LogInformation("fleet: the {Name} that was paired before is out of it, as another machine has its name now", name);
            state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"The {name} that was paired before is out of the fleet",
                $"The {name} that is paired now has another key, and a name can be one machine's only. The one before may no longer run commands on the machines of the fleet, nor they on it. "
                + $"If they are two machines, give one of them another name (pilot settings set machine), and pair the one before again ({PairItWays}).");
        }
        // A pairing from before there was a fleet came in when it was made, so that whoever took that machine out since is right.
        var known = _fleet.Of(key);
        var at = known is null ? grant.GrantedAt : After(known.At);
        _fleet.Keep(new FleetMember { Key = key, Name = name, Host = held.Host, Address = held.Address, At = at, By = options.Machine });
        if (!_fleet.IsIn(own))
        {
            _fleet.Keep(Me(own, _fleet.Of(own) is { } gone ? After(gone.At) : at));
        }
        logger?.LogInformation("fleet: {Name} is in it, as the two are paired both ways", name);
        return true;
    }

    // This machine was taken out, on another one. It keeps nothing of the fleet: it was let go by all of the others, and none of them is to command it.
    private async Task LeaveAsync(FleetMember gone, CancellationToken cancellationToken)
    {
        var held = new HeldGrants(_heldFile).Entries;
        var others = _fleet.In.Where(m => m.Key != gone.Key).Select(m => m.Key)
            .Concat(held.Select(e => PairedNode.TryRead(e.Token, out var key) && _grants.TryFind(key, out _) ? key.ToString() : null).OfType<string>()).Distinct().ToArray();
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in others)
        {
            if (LanPeerKey.TryParse(key, out var peer))
            {
                names.Add(_fleet.Of(key)?.Name ?? HeldFor(peer, held)?.Name ?? "another machine");
                await PutOutOfForceAsync(peer, cancellationToken);
            }
        }
        _fleet.LeaveOnly(gone);
        logger?.LogInformation("fleet: this machine was taken out of it on {By}", gone.By);
        if (names.Count > 0)
        {
            state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"This machine was taken out of the fleet on {gone.By}",
                $"It may no longer run commands on {string.Join(", ", names)}, nor they on it. To bring it back, pair it with one of them ({PairItWays}).");
        }
    }

    // Takes the machine a grant is of out of the fleet, as this machine's person said, and has the others told: what it is called, or null when it is in none. One that is paired both ways
    // and is not in the book yet counts too, as another machine may have it in its own.
    private async Task<string?> TakeOutAsync(LanGrant grant, LanPeerKey peer, CancellationToken cancellationToken)
    {
        string name;
        await _fleetGate.WaitAsync(cancellationToken);
        try
        {
            var key = peer.ToString();
            var held = HeldFor(peer, new HeldGrants(_heldFile).Entries);
            var member = _fleet.Of(key) is { Out: not true } known ? known
                : held is { Name: { } called } ? new FleetMember { Key = key, Name = called, Host = held.Host, At = grant.GrantedAt, By = options.Machine } : null;
            if (member is null)
            {
                return null;
            }
            name = member.Name;
            await PutOutOfForceAsync(peer, cancellationToken);
            _pairedNow.TryRemove(key, out _);
            _fleet.Keep(member with { At = After(_fleet.Of(key) is { } before && before.At > member.At ? before.At : member.At), By = options.Machine, Out = true });
            logger?.LogInformation("fleet: {Name} was taken out here", name);
        }
        finally
        {
            _fleetGate.Release();
        }
        TellFleetSoon();
        return name;
    }

    // Where a machine that may command this node was paired, when it is of the fleet or, paired both ways, may be; null for the others, and when that cannot be read.
    private string? FleetOf(LanPeerKey? peer, IReadOnlyList<HeldGrant> held)
    {
        try
        {
            return peer is null || GivesTokens ? null : _fleet.Of(peer.ToString()) is { Out: not true } member ? member.By : HeldFor(peer, held) is not null ? options.Machine : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Lets a machine of the fleet command this node, and keeps where its own is. False when another machine is called as it is.
    private async Task<bool> PutInForceAsync(FleetMember member, LanPeerKey peer, CancellationToken cancellationToken)
    {
        if (!_grants.TryFind(peer, out _))
        {
            await _grants.GrantAsync(member.Name, peer, cancellationToken);
        }
        var held = new HeldGrants(_heldFile);
        // A file that cannot be opened just now is left alone: the next round finds what is missing.
        if (held.EntriesOrNull() is not { } entries)
        {
            return true;
        }
        if (HeldFor(peer, entries) is not null)
        {
            return true;
        }
        if (Same(member.Name, options.Machine) || entries.Any(e => Same(e.Name, member.Name)))
        {
            return false;
        }
        // The address and the computer's name are what another machine says, so they are not taken away from a node that has them here.
        held.SavePaired(member.Name, entries.Any(e => Same(e.Address, member.Address)) ? "" : member.Address, PairedNode.Held(peer, member.At), entries.Any(e => Same(e.Host, member.Host)) ? null : member.Host);
        return true;
    }

    // Ends what the machine with that key may do here, and drops what is held for its node. True when there was any of the two.
    private async Task<bool> PutOutOfForceAsync(LanPeerKey peer, CancellationToken cancellationToken)
    {
        var granted = _grants.TryFind(peer, out var grant) && await EndGrantAsync(grant.Id, cancellationToken);
        return new HeldGrants(_heldFile).ForgetPeer(peer) || granted;
    }

    // Grants and holds what the book says and is missing: a file that was damaged or could not be opened, and a name that was another's.
    private async Task HealAsync(string own, CancellationToken cancellationToken)
    {
        await _fleetGate.WaitAsync(cancellationToken);
        try
        {
            _fleet.Save();
            foreach (var member in _fleet.In.Where(m => m.Key != own).ToArray())
            {
                if (LanPeerKey.TryParse(member.Key, out var peer))
                {
                    await PutInForceAsync(member, peer, cancellationToken);
                }
            }
        }
        finally
        {
            _fleetGate.Release();
        }
    }
}

/// <summary>
/// Has the machines of the fleet told who is in it (<see cref="NodeLan.TellFleetAsync"/>): as the node starts, at once when something changed or the network is back, and every
/// <see cref="Every"/>, for one that could not be reached then.
/// </summary>
internal sealed class FleetTalk(NodeLan lan, PresenceFleet fleet, TimeProvider time, IWakeSignal wake, ILogger<FleetTalk> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IDisposable? network = null;
        try
        {
            network = wake.Subscribe(lan.TellFleetSoon);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Where the network cannot be watched (a restricted container) the timer does it alone.
            logger.LogWarning(ex, "fleet: the network cannot be watched here, so the others are told every {Every} only", Every);
        }
        using var woken = network;
        using var timer = time.CreateTimer(_ => lan.TellFleetSoon(), null, Every, Every);
        lan.TellFleetSoon();
        try
        {
            await foreach (var _ in lan.FleetNews.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await lan.TellFleetAsync(fleet, stoppingToken);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && !stoppingToken.IsCancellationRequested)
                {
                    // A file that cannot be opened now, say. The node does not stop for it.
                    logger.LogWarning(ex, "fleet: this round came to nothing; the next is in {Every}", Every);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
