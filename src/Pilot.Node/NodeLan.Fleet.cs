using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>
/// The fleet: machines that are paired both ways, each with one of the others at least. A person pairs a new one once, with any of them. That one tells the others (<see cref="TellFleetAsync"/>), and each lets the new one
/// command it, and commands it, on that word. So n machines take n - 1 pairings, and one that is taken out on any of them (<see cref="RevokeAsync"/>) is out on all.
/// <para><b>Why a word is enough.</b> Two machines that command each other can each run anything on the other, so either could let a third one in there all along. What is said comes from a machine that proves its key, over an
/// encrypted connection.</para>
/// <para><b>Who is in it</b> no machine says. Each works it out from who was paired with whom and who was taken out (<see cref="FleetRoll"/>, which has the rules). So whoever came in through one that is taken out goes with it. A
/// machine that is paired one way only is in none: it is told nothing, and its word is not taken.</para>
/// <para><b>What it is called.</b> A name leads to a machine: commands go by it, and so does a removal. So it is one machine's. A new machine comes in under the name it was paired by, and after that only it says what it is
/// called (<see cref="FleetWord.Called"/>), over the connection that proves which one it is, and never as another is called here (<see cref="GoesByAsync"/>). One that has another's name is let in once it has its own.</para>
/// <para><b>The book and what is in force.</b> <see cref="FleetBook"/> keeps who is in the fleet, and this node grants and holds the same. The book is written first, with what has to end by it (<see cref="FleetBook.Ending"/>), and
/// what was not done when the node stopped is done when it is back (<see cref="HealAsync"/>).</para>
/// </summary>
public sealed partial class NodeLan
{
    /// <summary>How long a person who takes a machine out waits for the others to be told, so that the answer says which of them knows.</summary>
    private static readonly TimeSpan TellNow = TimeSpan.FromSeconds(5);

    /// <summary>How often one is looked for that is not in the fleet and has to hear of a removal still, and for how long: it does not ask these machines itself.</summary>
    private static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LookingFor = TimeSpan.FromDays(30);

    /// <summary>How many machines a card names of those that have not heard of a removal yet.</summary>
    private const int MostNamed = 4;

    private readonly FleetBook _fleet = new(FleetBook.FileIn(options.DataFolder), logger);
    private readonly SemaphoreSlim _fleetGate = new(1, 1);
    private readonly Channel<bool> _fleetNews = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    // What this machine's person was told of already and hears once only, by the machines it is about.
    private readonly ConcurrentDictionary<string, bool> _told = new(StringComparer.Ordinal);

    // When one that is not in the fleet was looked for last, by its key.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lookedFor = new(StringComparer.Ordinal);

    /// <summary>The other machines as this node reaches them; null while it does not talk to any.</summary>
    internal IFleet? Fleet { get; set; }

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

    private static HeldGrant? HeldFor(LanPeerKey peer, IEnumerable<HeldGrant> entries) => entries.FirstOrDefault(e => e.Name is not null && HeldGrants.IsOf(e, peer));

    // Whether the machine with that key may command this node, and is commanded from here.
    private bool IsBothWays(LanPeerKey peer) => _grants.TryFind(peer, out _) && HeldFor(peer, new HeldGrants(_heldFile).Entries) is not null;

    /// <summary>
    /// Whether the machine with that key is in this one's fleet, by the book: who is in it is paired with this machine both ways (<see cref="PutInForceAsync"/>), so it may run anything here anyway, and its
    /// word is taken as this node's own read is (<see cref="IFleetPeer.InFleet"/>). The word of any other machine starts nothing here. While the book cannot be opened nobody is.
    /// </summary>
    public bool IsOfFleet(LanPeerKey peer) => Members() is var (_, others, _) && others.Any(m => m.Key == peer.ToString());

    /// <summary>Whether a request comes from a machine of the fleet: one that proved its key on an encrypted connection (<see cref="SealedPeer"/>), and is in it by <see cref="IsOfFleet(LanPeerKey)"/>.</summary>
    public bool IsOfFleet(HttpContext context) => context.Features.Get<SealedPeer>() is { } peer && IsOfFleet(peer.Key);

    // Who is in the fleet, made from what was here before when the book is not there in its present form (FleetBook.TakeOver). With the grants read, and under the gate once the node runs.
    private FleetRoll Open(string own)
    {
        if (_fleet.IsNew && new HeldGrants(_heldFile).EntriesOrNull() is { } held)
        {
            _fleet.TakeOver(own, options.Machine, _grants.All.Select(g => (Grant: g, Held: g.PeerKey is { } peer ? HeldFor(peer, held) : null)).Where(p => p.Held is not null)
                .Select(p => (new FleetMachine { Key = $"{p.Grant.PeerKey}", Name = p.Held?.Name ?? "", Host = p.Held?.Host, Address = p.Held?.Address ?? "" }, p.Grant.GrantedAt)), time.GetUtcNow());
        }
        return _fleet.Roll;
    }

    // Open, as soon as the grants are read. What cannot be opened then is with the first round (HealAsync).
    private void OpenFleet()
    {
        try
        {
            if (!OverSshAlone && OwnKey() is { } own)
            {
                Open(own);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "fleet: who is in it cannot be read yet; that is tried again");
        }
    }

    // The machines of the fleet but for this one, the nearest first; none when that cannot be read.
    private (FleetRoll Roll, FleetRoll.Reached[] Others, string? Own) Members()
    {
        try
        {
            return !OverSshAlone && OwnKey() is { } own && _fleet.Roll is var roll ? (roll, [.. roll.Reach(own).Skip(1)], own) : (FleetRoll.Empty, [], null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (FleetRoll.Empty, [], null);
        }
    }

    /// <summary>The other machines of the fleet, by name, but for those called <paramref name="but"/> and the one with the key <paramref name="key"/>; none when that cannot be read.</summary>
    private string[] FleetNames(string? but = null, string? key = null) =>
        Members() is var (roll, others, _) ? [.. others.Where(m => m.Key != key).Select(m => roll.NameOf(m.Key)).OfType<string>().Where(n => !Same(n, but)).Order(StringComparer.OrdinalIgnoreCase)] : [];

    /// <summary>
    /// One round: each machine of the fleet is told what this node knows, and its answer is taken. One that is in the fleet no more asks these machines itself, and is told then. It is looked for only where it has to hear of
    /// a removal still (<see cref="FleetOut.Unheard"/>).
    /// </summary>
    public async Task TellFleetAsync(CancellationToken cancellationToken)
    {
        // A node that is reached over SSH alone could not be told anything by the others.
        if (OverSshAlone || Fleet is not { } fleet || OwnKey() is not { } own)
        {
            return;
        }
        await EnsureLoadedAsync(cancellationToken);
        await HealAsync(own, cancellationToken);
        var members = _fleet.Roll.Reach(own).Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
        await Task.WhenAll(fleet.Peers().Select(p => PairedNode.TryRead(p.HeldAs, out var key) && members.Contains(key.ToString()) ? TellAsync(p, key, own, cancellationToken) : Task.CompletedTask)
            .Concat(LookFor(fleet, own, members, cancellationToken)));
        SayUnheard();
    }

    private IEnumerable<Task> LookFor(IFleet fleet, string own, HashSet<string> members, CancellationToken cancellationToken)
    {
        var (roll, now) = (_fleet.Roll, time.GetUtcNow());
        foreach (var key in roll.Out.Values.Where(o => now - o.Since < LookingFor).SelectMany(o => o.Unheard).Distinct(StringComparer.Ordinal).Where(k => !members.Contains(k)))
        {
            if (roll.Machines.GetValueOrDefault(key) is { Address.Length: > 0 } machine && LanPeerKey.TryParse(key, out var peer) && !(_lookedFor.TryGetValue(key, out var last) && now - last < LookEvery)
                && fleet.At(new HeldGrant(machine.Name, machine.Address, PairedNode.Held(peer, now))) is { } there)
            {
                _lookedFor[key] = now;
                yield return TellAsync(there, peer, own, cancellationToken);
            }
        }
    }

    private async Task TellAsync(IFleetPeer peer, LanPeerKey key, string own, CancellationToken cancellationToken)
    {
        FleetWord? answer;
        try
        {
            answer = await peer.TellFleetAsync(Word(own, key.ToString()), cancellationToken);
        }
        catch (Exception ex) when ((FleetAdmission.Unreachable(ex) || ex is JsonException) && !cancellationToken.IsCancellationRequested)
        {
            // It is told with the next round, or asks itself when it is back.
            return;
        }
        // None from a pilot that is too old for this, nor from a machine that does not know this one.
        if (answer is not null)
        {
            await TakeAsync(key, answer, NodeClient.IsLoopback(peer.Endpoint), own, cancellationToken);
        }
    }

    // What this node says to the machine with that key.
    private FleetWord Word(string own, string to)
    {
        var held = new HeldGrants(_heldFile).Entries;
        var roll = _fleet.Roll;
        // Where it was reached last, and not where it was when it was paired.
        return roll.Word(own, options.Machine, roll.IsIn(own, to), m => LanPeerKey.TryParse(m.Key, out var peer) && HeldFor(peer, held) is { Address.Length: > 0 } now ? now.Address : m.Address, time.GetUtcNow());
    }

    /// <summary>
    /// <c>POST /api/v1/fleet</c>: another machine, the one that proved <paramref name="peer"/>, says whom it was paired with and who was taken out, and is told what this node knows. One that is not in the fleet any more is told of
    /// the removals alone, so that it stops counting itself in, and of what it says itself little is taken (<see cref="FleetRoll.Take"/>).
    /// </summary>
    /// <param name="near">Whether it comes from this machine's own loopback.</param>
    /// <param name="read">Reads what it says, which is not looked at before it is known who says it.</param>
    public async Task<ResponseEnvelope<FleetWord>> AnswerFleetAsync(LanPeerKey? peer, bool near, Func<Task<FleetWord?>> read, CancellationToken cancellationToken)
    {
        if (peer is null || OverSshAlone || OwnKey() is not { } own)
        {
            return ResponseEnvelope<FleetWord>.Fail("the machines of a fleet are paired, and say this over that connection", 409);
        }
        await EnsureLoadedAsync(cancellationToken);
        if (!_fleet.Roll.Knows(peer.ToString()))
        {
            return ResponseEnvelope<FleetWord>.Fail("this node is not paired both ways with that machine", 409);
        }
        if (await read() is not { } word)
        {
            return ResponseEnvelope<FleetWord>.Fail("the body does not say who was paired and who was taken out, or its pilot is older than this one");
        }
        await TakeAsync(peer, word, near, own, cancellationToken);
        return ResponseEnvelope<FleetWord>.Ok(Word(own, peer.ToString()));
    }

    // Takes in what the machine with the key from says.
    private async Task TakeAsync(LanPeerKey from, FleetWord word, bool near, string own, CancellationToken cancellationToken)
    {
        var changed = false;
        await _fleetGate.WaitAsync(cancellationToken);
        try
        {
            var before = Open(own);
            var after = before.Take(own, from.ToString(), Sound(word, from, near), time.GetUtcNow(), out var contested);
            changed = after != before;
            if (after.HeardBy(from.ToString(), word) is var now && now != before)
            {
                await FollowAsync(own, before, now, PairingDoer.Fleet, cancellationToken);
            }
            if (contested && _told.TryAdd($"contested {from}", true) && before.NameOf(from.ToString()) is { } name)
            {
                state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{name} has this machine as out of the fleet",
                    $"One that is out of it here had said so there. Nothing changed on this machine. For {name} to be commanded from here again, pair the two ({PairItWays}).");
            }
            if (after.IsIn(own, from.ToString()))
            {
                await GoesByAsync(own, from, MachinePrefixes.Normalise(word.Called), cancellationToken);
            }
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

    // What was told, in the form this node keeps it in: names are shown on cards, what is held here is found by keys and names, and an address is connected to.
    private FleetWord Sound(FleetWord told, LanPeerKey from, bool near)
    {
        var unread = 0;
        var paired = new List<FleetPairing>();
        foreach (var pairing in told.Paired.Take(FleetRoll.MostTold))
        {
            if (LanPeerKey.TryParse(pairing.Key, out _) && MachinePrefixes.Normalise(pairing.Name) is { } name)
            {
                // Another machine's loopback is not this one's.
                var address = AddressIn(pairing.Address) is { } at && (near || !NodeClient.IsLoopback(at)) ? at : "";
                paired.Add(pairing with
                {
                    Name = name, Address = address, Host = pairing.Host is { } host && NodeTargets.IsHostName(host) ? host : null, Knew = Ids(pairing.Knew, FleetPaired.Most), Stands = Ids(pairing.Stands, FleetPaired.Most),
                });
            }
            else
            {
                unread++;
            }
        }
        var takenOut = new List<FleetRemoval>();
        foreach (var gone in told.TakenOut.Take(FleetRoll.MostTold))
        {
            // A removal counts whatever it says of names.
            if (LanPeerKey.TryParse(gone.Key, out _))
            {
                takenOut.Add(gone with
                {
                    Name = MachinePrefixes.Normalise(gone.Name) ?? "a machine", By = MachinePrefixes.Normalise(gone.By) ?? "another machine", Via = [.. gone.Via.TakeLast(FleetRoll.MostVia).Where(k => LanPeerKey.TryParse(k, out _))],
                    Ids = Ids(gone.Ids, FleetRoll.MostRemovals),
                });
            }
            else
            {
                unread++;
            }
        }
        if (unread > 0 && _told.TryAdd($"unread {from}", true))
        {
            logger?.LogWarning("fleet: {Count} of what {From} says of others cannot be read, and is not taken (said once)", unread, _fleet.Roll.NameOf(from.ToString()));
        }
        return told with { Paired = [.. paired], TakenOut = [.. takenOut] };

        static string[] Ids(string[] told, int most) => [.. told.Where(FleetRoll.IsId).TakeLast(most)];
    }

    // A host and a port that a connection can be made to, or null.
    private static string? AddressIn(string? address) =>
        address is { Length: > 0 and < 300 } && NodeClient.IsEndpoint(address, out var endpoint, out var name) && name is null
        && int.TryParse(endpoint.AsSpan(endpoint.LastIndexOf(':') + 1), out var port) && port is >= 1 and <= 65535 && Uri.TryCreate($"http://{endpoint}/", UriKind.Absolute, out _) ? endpoint : null;

    private const string PairItWays = "pilot connect, or its row on the Fleet page";

    // Writes the book, and has this node grant and hold what it says now: whoever is in the fleet no more is put out of force, and whoever is new is let in. By another machine's word this one's person is told of both.
    private async Task FollowAsync(string own, FleetRoll before, FleetRoll after, PairingDoer by, CancellationToken cancellationToken)
    {
        var (was, now) = (before.Reach(own), after.Reach(own));
        var gone = was.Select(m => m.Key).Except(now.Select(m => m.Key), StringComparer.Ordinal).ToArray();
        // Where they were reached last goes with what is held for them, and they may have to be looked for.
        var held = new HeldGrants(_heldFile).Entries;
        var last = gone.Select(k => after.Machines.GetValueOrDefault(k) is { } machine && LanPeerKey.TryParse(k, out var peer) && HeldFor(peer, held) is { Address.Length: > 0 } at ? machine with { Address = at.Address } : null);
        _fleet.Keep(after with { Machines = after.Machines.SetItems(last.OfType<FleetMachine>().Select(m => KeyValuePair.Create(m.Key, m))) }, gone);
        foreach (var key in gone)
        {
            await EndAsync(key, by, cancellationToken);
        }
        if (by == PairingDoer.Fleet)
        {
            SayWhoWent(own, before, after);
        }
        foreach (var (key, through) in now.ExceptBy(was.Select(m => m.Key), m => m.Key, StringComparer.Ordinal))
        {
            // Nothing is new to this machine's person when the two were paired with each other already.
            if (after.Machines.GetValueOrDefault(key) is not { } machine || !LanPeerKey.TryParse(key, out var peer) || IsBothWays(peer))
            {
                continue;
            }
            var on = through is null || through == own ? options.Machine : after.NameOf(through);
            if (await PutInForceAsync(own, after, machine, peer, PairingDoer.Fleet, cancellationToken))
            {
                logger?.LogInformation("fleet: {Name} is in it, paired on {By}", machine.Name, on);
                state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{machine.Name} joined the fleet, paired on {on}",
                    $"It may run any command here, as {machine.Name}/…, and this machine any command on {machine.Name}, until it is taken out of the fleet (pilot grants on any machine of it).");
            }
            else
            {
                SayClash(key, machine.Name, $"A second {machine.Name} joined the fleet, paired on {on}",
                    $"It is not let in on this machine, nor commanded from here, as {machine.Name} is another one's name. Give one of the two another name, on that machine: pilot settings set machine.");
            }
        }
    }

    // Once for each machine and name, however often it comes back to it.
    private void SayClash(string key, string name, string title, string detail)
    {
        if (_told.TryAdd($"clash {key} {name}", true))
        {
            state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, title, detail);
        }
    }

    // Who is in the fleet no more, by the word of another machine.
    private void SayWhoWent(string own, FleetRoll before, FleetRoll after)
    {
        var was = before.Reach(own).Skip(1).ToArray();
        var now = after.Reach(own).Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
        if (after.Out.GetValueOrDefault(own) is { } self && self != before.Out.GetValueOrDefault(own))
        {
            var by = By(after, self);
            logger?.LogInformation("fleet: this machine was taken out of it on {By}", by);
            if (was.Where(m => !now.Contains(m.Key)).Select(m => before.NameOf(m.Key)).Order(StringComparer.OrdinalIgnoreCase).ToArray() is { Length: > 0 } names)
            {
                state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"This machine was taken out of the fleet on {by}",
                    $"It may no longer run commands on {string.Join(", ", names)}, nor they on it. To bring it back, pair it with one of them ({PairItWays}). {IfNobodyDid(by)}");
            }
            return;
        }
        foreach (var (key, through) in was.Where(m => !now.Contains(m.Key)))
        {
            var name = before.NameOf(key);
            if (after.Out.GetValueOrDefault(key) is { } gone && gone != before.Out.GetValueOrDefault(key))
            {
                var by = By(after, gone);
                logger?.LogInformation("fleet: {Name} was taken out on {By}", name, by);
                state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{name} was taken out of the fleet on {by}",
                    $"It may no longer run commands on this machine, nor this one on it. To bring it back, pair it with any machine of the fleet ({PairItWays}). {IfNobodyDid(by)}");
            }
            else
            {
                SayWentAlong(name, before.NameOf(through ?? ""));
            }
        }

        // What the machine is called here on which it was said first, where it is known: that one says by its key which it is, and the name comes along.
        static string By(FleetRoll roll, FleetOut gone) => gone.Via is [var first, ..] && roll.Machines.GetValueOrDefault(first) is { } machine ? machine.Name : gone.By;

        // A person who reads of a removal that is none of theirs has a machine in the fleet that somebody else uses.
        static string IfNobodyDid(string by) => $"If nobody did that on {by}, take {by} out as well.";
    }

    private void SayWentAlong(string? name, string? through)
    {
        logger?.LogInformation("fleet: {Name} is out of it with {Through}", name, through);
        state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{name} is out of the fleet with {through}",
            $"It was {through} that had brought it in. If {name} is yours, pair it with any machine of the fleet ({PairItWays}).");
    }

    /// <summary>
    /// Whether <paramref name="name"/> is what another machine is called here than the one with the key <paramref name="key"/>: this one, one of the fleet, or one that something is held for or that was paired.
    /// </summary>
    private bool IsAnothers(string name, LanPeerKey key) =>
        Same(name, options.Machine) || Members() is var (roll, others, _) && others.Any(m => m.Key != key.ToString() && Same(roll.NameOf(m.Key), name)) || IsAnothersInForce(name, key);

    private bool IsAnothersInForce(string name, LanPeerKey key) =>
        Same(name, options.Machine) || new HeldGrants(_heldFile).Entries.Any(e => Same(e.Name, name) && !HeldGrants.IsOf(e, key)) || IsCommander(name, key);

    // The grants of other machines than the one with the key but that may command this node under that name, those that are paired one way too.
    private LanGrant[] Commanders(string name, LanPeerKey? but) => [.. _grants.All.Where(g => g.PeerKey is { } other && other != but && Same(NameOf(g), name))];

    private bool IsCommander(string name, LanPeerKey? but) => Commanders(name, but).Length > 0;

    // One that only commands this machine gives up its name to the one with the key peer, which this machine was paired with one way (LetInBothWaysAsync has it for both).
    private async Task EndCommandersAsync(string name, LanPeerKey peer, CancellationToken cancellationToken)
    {
        foreach (var commander in Commanders(name, peer))
        {
            await EndGrantAsync(commander.Id, PairingDoer.Person, cancellationToken);
            SayCommandsNoMore(name);
        }
    }

    private void SayCommandsNoMore(string name) =>
        state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"The {name} that was paired before may command this machine no more",
            $"The {name} that is paired now has another key, and a name can be one machine's only. If they are two machines, give one of them another name (pilot settings set machine), and pair the one before again ({PairItWays}).");

    /// <summary>Whether a machine of the fleet, one that something is held for, or one that may command this node is called <paramref name="name"/>: this one may not be then.</summary>
    public async Task<bool> IsAnothersAsync(string name, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        return FleetNames().Any(n => Same(n, name)) || new HeldGrants(_heldFile).ByName(name) is not null || IsCommander(name, null);
    }

    // The machine with the key from, which is in the fleet, says that it is called name. It goes by that here from now on, unless another one does: then it keeps the name it has, and this machine's person is told.
    private async Task GoesByAsync(string own, LanPeerKey from, string? name, CancellationToken cancellationToken)
    {
        var roll = _fleet.Roll;
        var held = new HeldGrants(_heldFile);
        if (name is null || roll.Machines.GetValueOrDefault(from.ToString()) is not { } machine || Same(machine.Name, name) && Same(HeldFor(from, held.Entries)?.Name ?? name, name))
        {
            return;
        }
        if (IsAnothers(name, from))
        {
            SayClash(machine.Key, name, $"{machine.Name} says that it is called {name}, as another machine is here",
                $"It is {machine.Name} on this machine as before, and {name} is still the other one. Give one of the two another name, on that machine: pilot settings set machine.");
            return;
        }
        held.Rename(from, name);
        var renamed = machine with { Name = name };
        _fleet.Keep(roll with { Machines = roll.Machines.SetItem(machine.Key, renamed) });
        await PutInForceAsync(own, roll, renamed, from, PairingDoer.Fleet, cancellationToken);
        if (!Same(machine.Name, name))
        {
            logger?.LogInformation("fleet: {Name} is called {Now} now", machine.Name, name);
            state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"{machine.Name} is called {name} now",
                $"The machine said so itself. Commands go there with --node {name}, and it is taken out of the fleet under that name.");
        }
    }

    /// <summary>
    /// A person has just paired this machine with the one that has the key <paramref name="peer"/>, both ways: it is in the fleet from now on, whatever is still said of it from before, and may command this node, which keeps where
    /// that one's is. One that had its name until now goes: it was set up anew, or a person gave the name to this one.
    /// </summary>
    /// <param name="held">What this machine's user holds for other nodes.</param>
    /// <param name="at">Where its node is.</param>
    /// <param name="pairing">What is held for it.</param>
    internal async Task LetInBothWaysAsync(HeldGrants held, string name, string at, string pairing, string? host, LanPeerKey peer, CancellationToken cancellationToken)
    {
        host = host is not null && NodeTargets.IsHostName(host) ? host : null;
        await EnsureLoadedAsync(cancellationToken);
        await _fleetGate.WaitAsync(cancellationToken);
        try
        {
            var own = OwnKey();
            var before = own is null ? FleetRoll.Empty : Open(own);
            var after = before;
            var key = peer.ToString();
            var named = own is null ? [] : before.Reach(own).Where(m => m.Key != own && m.Key != key && Same(before.NameOf(m.Key), name)).ToArray();
            // One that only commands this machine under that name is in no fleet to go from, and gives its place up all the same.
            var commanders = Commanders(name, peer);
            if (own is not null)
            {
                foreach (var one in named)
                {
                    after = after.TakeOut(own, one.Key, options.Machine, time.GetUtcNow());
                }
                after = after.Pair(own, new FleetMachine { Key = key, Name = name, Host = host, Address = at }, time.GetUtcNow());
                // One that went from the fleet under that name, and was to hear of a removal still, is this machine from before it was set up anew.
                foreach (var gone in after.Out.Values.SelectMany(o => o.Unheard).Distinct(StringComparer.Ordinal).Where(k => !after.IsIn(own, k) && Same(after.NameOf(k), name)).ToArray())
                {
                    after = after.GiveUpOn(gone);
                }
                // With those that go by it: what they may do here ends also when this comes to a stop in between (HealAsync).
                _fleet.Keep(after, before.Reach(own).Select(m => m.Key).Except(after.Reach(own).Select(m => m.Key), StringComparer.Ordinal).Concat(commanders.Select(g => $"{g.PeerKey}")));
                _fleet.Ended(key);
            }
            try
            {
                foreach (var commander in commanders)
                {
                    await EndGrantAsync(commander.Id, PairingDoer.Person, cancellationToken);
                }
                await GrantAsync(name, peer, PairingDoer.Person, cancellationToken);
                held.SavePaired(name, at, pairing, host);
                if (own is not null)
                {
                    await FollowAsync(own, before, after, PairingDoer.Person, cancellationToken);
                }
            }
            catch (Exception ex) when (own is not null && ex is IOException or UnauthorizedAccessException)
            {
                // The two are paired: the book has it. What could not be written beside that comes with the next round (HealAsync), as it does after a stop.
                logger?.LogWarning(ex, "fleet: {Name} is paired, and what goes with that could not be written yet; that is tried again", name);
            }
            if (own is not null)
            {
                foreach (var _ in named)
                {
                    logger?.LogInformation("fleet: the {Name} that was paired before is out of it, as another machine has its name now", name);
                    state.RaiseCard(CardBin.Handled, CardKinds.FleetChanged, Verbs.NodeTarget, $"The {name} that was paired before is out of the fleet",
                        $"The {name} that is paired now has another key, and a name can be one machine's only. The one before may no longer run commands on the machines of the fleet, nor they on it. "
                        + $"If they are two machines, give one of them another name (pilot settings set machine), and pair the one before again ({PairItWays}).");
                }
                foreach (var _ in commanders.Where(g => !named.Any(m => m.Key == $"{g.PeerKey}")))
                {
                    SayCommandsNoMore(name);
                }
                foreach (var along in WentAlong(own, before, after, named.Select(m => m.Key)))
                {
                    SayWentAlong(along, name);
                }
            }
        }
        finally
        {
            _fleetGate.Release();
        }
        TellFleetSoon();
    }

    // Who is in the fleet no more because those that were taken out are not, by name.
    private static string[] WentAlong(string own, FleetRoll before, FleetRoll after, IEnumerable<string> takenOut)
    {
        var now = after.Reach(own).Select(m => m.Key).Concat(takenOut).ToHashSet(StringComparer.Ordinal);
        return [.. before.Reach(own).Where(m => !now.Contains(m.Key)).Select(m => before.NameOf(m.Key)).OfType<string>().Order(StringComparer.OrdinalIgnoreCase)];
    }

    // What a person is told before they type, when the name of the machine they pair with, whose key is peer, is another one's here: whose place it takes and what becomes of that one, and who goes from the fleet with it. Null when the
    // name is no other's.
    private (string Goes, string Warning)? PlaceTakenBy(string name, LanPeerKey peer, bool bothWays)
    {
        if (!IsAnothers(name, peer))
        {
            return null;
        }
        if (bothWays && Members() is (var roll, var others, { } own) && others.Select(m => m.Key).Where(k => k != peer.ToString() && Same(roll.NameOf(k), name)).ToArray() is { Length: > 0 } named)
        {
            var after = named.Aggregate(roll, (left, key) => left.TakeOut(own, key, options.Machine, time.GetUtcNow())).Pair(own, new FleetMachine { Key = peer.ToString(), Name = name }, time.GetUtcNow());
            return (HeldGrants.LeavesTheFleet, HeldGrants.TakesPlace(name, HeldGrants.LeavesTheFleet, WentAlong(own, roll, after, named)));
        }
        var goes = IsCommander(name, peer) ? HeldGrants.CommandsNoMore : HeldGrants.IsCommandedNoMore;
        return (goes, HeldGrants.TakesPlace(name, goes));
    }

    // Takes the machine with that key out of the fleet, as this machine's person said or a session of theirs, and tells the others: what came of it, or null when it is in none.
    private async Task<string?> TakeOutAsync(LanPeerKey peer, PairingDoer by, CancellationToken cancellationToken)
    {
        if (OverSshAlone || OwnKey() is not { } own)
        {
            return null;
        }
        var key = peer.ToString();
        string name;
        string[] along, cutOff;
        await _fleetGate.WaitAsync(cancellationToken);
        try
        {
            var before = Open(own);
            if (!before.IsIn(own, key))
            {
                return null;
            }
            name = before.NameOf(key) ?? "";
            var after = before.TakeOut(own, key, options.Machine, time.GetUtcNow());
            along = WentAlong(own, before, after, [key]);
            cutOff = [.. before.CutOff(own, time.GetUtcNow()).Where(k => k != key)];
            await FollowAsync(own, before, after, by, cancellationToken);
            logger?.LogInformation("fleet: {Name} was taken out here{Along}", name, along.Length == 0 ? "" : $", and {string.Join(", ", along)} with it");
        }
        finally
        {
            _fleetGate.Release();
        }
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            limit.CancelAfter(TellNow);
            try
            {
                await TellFleetAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Whoever has not answered by now is told with the next round.
            }
        }
        SayUnheard();
        TellFleetSoon();
        var roll = _fleet.Roll;
        var members = roll.Reach(own).Skip(1).Select(m => m.Key).ToArray();
        var unheard = roll.Out.GetValueOrDefault(key) is { } gone ? gone.Unheard : [];
        return $"{name} is out of the fleet: it may no longer command this machine, nor this one it"
            + (along is [] ? "" : $". {And(along)} {(along is [_] ? "is" : "are")} out with it, as {name} had brought {(along is [_] ? "it" : "them")} in: pair {(along is [_] ? "it" : "each")} again if it is yours")
            + (Names(members.Where(k => !unheard.Contains(k))) is { Length: > 0 } know ? $". {And(know)} {(know is [_] ? "knows" : "know")}" : "")
            + (Names(unheard.Where(k => members.Contains(k) || !cutOff.Contains(k))) is { Length: > 0 } waiting
                ? $". {And(waiting)} {(waiting is [_] ? "has" : "have")} not heard of it yet, and until then {name} may command {(waiting is [_] ? "it" : "them")}: {(waiting is [_] ? "it is" : "they are")} told as soon as {(waiting is [_] ? "it answers" : "they answer")}" : "")
            + (Names(cutOff) is { Length: > 0 } lost ? $". {And(lost)}, which went from the fleet before by another machine's word, {(lost is [_] ? "is" : "are")} told too. If that was not you, pair {(lost is [_] ? "it" : "them")} again" : "");

        string[] Names(IEnumerable<string> keys) => [.. keys.Select(roll.NameOf).OfType<string>().Order(StringComparer.OrdinalIgnoreCase)];
    }

    // A card that says who has not heard yet of the removals that a person did here, those that are out of the fleet themselves among them. It says so of fewer as they hear, and closes itself with the last one, or when the one that was
    // taken out is in again.
    private void SayUnheard()
    {
        var (roll, others, own) = Members();
        if (own is null)
        {
            return;
        }
        var members = others.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
        var card = state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == CardKinds.FleetUnheard);
        var now = time.GetUtcNow();
        // One that is out itself is looked for so long, and nobody is told after that that it is waited for.
        FleetOut[] gone = [.. roll.Out.Values.Where(o => o.Via is [] && !members.Contains(o.Key)).Select(o => now - o.Since < LookingFor ? o : o with { Unheard = [.. o.Unheard.Where(members.Contains)] })
            .Where(o => o.Unheard is not []).OrderBy(o => o.Since)];
        if (gone is [])
        {
            if (card is not null)
            {
                state.CloseCard(card.Id, "each of them has heard, or need not any more", "node");
            }
            return;
        }
        string[] waited = [.. gone.SelectMany(o => o.Unheard).Distinct(StringComparer.Ordinal)];
        var (stay, went) = (waited.Where(members.Contains).ToArray(), waited.Where(k => !members.Contains(k)).ToArray());
        var one = waited is [_];
        var title = $"{Names(waited)} {(one ? "has" : "have")} not heard yet {(gone is [var single] ? $"that {roll.NameOf(single.Key)} is" : "who is")} out of the fleet";
        var detail = string.Join(" ", gone.Select(o => $"{roll.NameOf(o.Key)} may go on commanding {Names(o.Unheard)} until {(o.Unheard is [_] ? "it has" : "they have")}."))
            + (one ? " It is told as soon as it answers, and this card goes." : " Each is told as soon as it answers, and this card goes with the last of them.")
            + (stay is [] ? "" : $" If {(stay is [_] ? $"{Names(stay)} is" : "one of them is")} gone for good, take it out as well.")
            + (went is [] ? "" : $" {Names(went)} {(went is [_] ? "is" : "are")} out of the fleet here too.");
        CardChoice[] choices = [.. _grants.All.Where(g => stay.Contains(g.PeerKey?.ToString())).Select(g => (g.Id, Name: roll.NameOf($"{g.PeerKey}"))).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Take(MostNamed)
            .Select(g => new CardChoice
            {
                Label = $"Take {g.Name} out too", Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [g.Id], Consequence = $"{g.Name} leaves the fleet as well, on every machine of it. You see it in the grants.",
            })];
        var cause = string.Join(' ', gone.Select(o => o.Own));
        if (card is not null)
        {
            state.UpdateCard(card.Id, title, detail, choices, link: null, cause: cause);
        }
        // Once for each removal: a person who dismissed it knows, also after the node was started again.
        if (card is null)
        {
            _fleet.Dismissed(state.CardsOf(CardKinds.FleetUnheard, Verbs.NodeTarget).Where(NodeState.IsPersonsDismissal).SelectMany(c => (c.Cause ?? "").Split(' ')).ToHashSet(StringComparer.Ordinal));
        }
        if (gone.Count(o => _told.TryAdd($"unheard {o.Own}", true) && !IsDismissed(o)) > 0 && card is null)
        {
            state.RaiseCard(CardBin.ForYou, CardKinds.FleetUnheard, Verbs.NodeTarget, title, detail, choices, cause: cause);
        }

        bool IsDismissed(FleetOut removal) => _fleet.Roll.Out.GetValueOrDefault(removal.Key) is { IsDismissed: true } kept && kept.Own == removal.Own;

        // One that went with the machine that brought it in can be one of many.
        string Names(IEnumerable<string> keys)
        {
            string[] names = [.. keys.Select(k => roll.NameOf(k)).OfType<string>().Order(StringComparer.OrdinalIgnoreCase)];
            return names.Length > MostNamed ? $"{string.Join(", ", names.Take(MostNamed))} and {names.Length - MostNamed} more" : And(names);
        }
    }

    private static string And(string[] names) => names is [.. var some, var last] && some.Length > 0 ? $"{string.Join(", ", some)} and {last}" : string.Join("", names);

    // The machine that one of the fleet was paired with, and what goes with it: null for one that is in none.
    private (string? On, string[]? Along) FleetOf(LanPeerKey? peer)
    {
        if (peer?.ToString() is not { } key || Members() is not (var roll, var others, { } own) || others.FirstOrDefault(m => m.Key == key) is not { Key: not null } member)
        {
            return (null, null);
        }
        var without = roll.Reach(own, but: key).Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
        var along = others.Where(m => m.Key != key && !without.Contains(m.Key)).Select(m => roll.NameOf(m.Key)).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return (member.Through is null || member.Through == own ? options.Machine : roll.NameOf(member.Through), along.Length == 0 ? null : along);
    }

    // Lets a machine of the fleet command this node, and keeps where its own is. False when another machine is called as it is, and nothing is done then.
    private async Task<bool> PutInForceAsync(string own, FleetRoll roll, FleetMachine machine, LanPeerKey peer, PairingDoer by, CancellationToken cancellationToken)
    {
        var held = new HeldGrants(_heldFile);
        // A file that cannot be opened just now is left alone: the next round finds what is missing.
        if (held.EntriesOrNull() is not { } entries)
        {
            return true;
        }
        if (IsAnothersInForce(machine.Name, peer))
        {
            return false;
        }
        if (!_grants.TryFind(peer, out _))
        {
            await GrantAsync(machine.Name, peer, by, cancellationToken);
        }
        if (HeldFor(peer, entries) is null)
        {
            var at = roll.Reach(own).FirstOrDefault(m => m.Key == machine.Key).Through is { } through && roll.Pairings.TryGetValue((through, machine.Key), out var paired) ? paired.At : time.GetUtcNow();
            // The address and the computer's name are what another machine says, so they are not taken away from a node that has them here, or had that address before.
            held.SavePaired(machine.Name, entries.Any(e => Same(e.Address, machine.Address) || Same(e.Before, machine.Address)) ? "" : machine.Address, PairedNode.Held(peer, at), entries.Any(e => Same(e.Host, machine.Host)) ? null : machine.Host);
        }
        return true;
    }

    // Ends what the machine with that key may do here, and drops what is held for its node. What cannot be written now is done with the next round.
    private async Task EndAsync(string key, PairingDoer by, CancellationToken cancellationToken)
    {
        try
        {
            if (LanPeerKey.TryParse(key, out var peer))
            {
                if (_grants.TryFind(peer, out var grant))
                {
                    await EndGrantAsync(grant.Id, by, cancellationToken);
                }
                new HeldGrants(_heldFile).ForgetPeer(peer);
            }
            _fleet.Ended(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "fleet: what {Name} may do here could not be ended yet; that is tried again", _fleet.Roll.NameOf(key));
        }
    }

    // Has the node grant and hold what the book says: what was not done when the node stopped, a file that was damaged or could not be opened, and a name that was another's.
    private async Task HealAsync(string own, CancellationToken cancellationToken)
    {
        await _fleetGate.WaitAsync(cancellationToken);
        try
        {
            var roll = Open(own);
            _fleet.Save();
            foreach (var key in _fleet.Ending)
            {
                await EndAsync(key, PairingDoer.Pilot, cancellationToken);
            }
            foreach (var (key, _) in roll.Reach(own).Skip(1))
            {
                if (roll.Machines.GetValueOrDefault(key) is { } machine && LanPeerKey.TryParse(key, out var peer))
                {
                    await PutInForceAsync(own, roll, machine, peer, PairingDoer.Pilot, cancellationToken);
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
/// Has the machines of the fleet told who was paired and who was taken out (<see cref="NodeLan.TellFleetAsync"/>): as the node starts, at once when something changed or the network is back, and every
/// <see cref="Every"/>, for one that could not be reached then.
/// </summary>
internal sealed class FleetTalk(NodeLan lan, PresenceFleet fleet, TimeProvider time, IWakeSignal wake, ILogger<FleetTalk> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        lan.Fleet = fleet;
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
                    await lan.TellFleetAsync(stoppingToken);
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
