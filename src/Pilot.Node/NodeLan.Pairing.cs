using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Pairing (LAN.Lib's): another machine and this one show each other their keys, and each works out the same two codes from them. Each machine shows one, a person types it on the other, and that one compares it with its
/// own. From then on the two talk encrypted (<see cref="SealedLan"/>), each knowing the other by its key, over any network.
/// <para><b>This node is asked</b> (<see cref="AskPairingAsync"/>, <see cref="ShowKey"/>): the ask is one of <see cref="_asks"/> like one for a token. Its card says that a machine wants to pair, and opens the pairing's
/// window, where the code of that machine's screen is typed (<see cref="TypeAsync"/>). Only when it is right does this machine show its own, to be typed over there.</para>
/// <para><b>This node asks</b> another: see <see cref="PairAsync"/> (NodeLan.Asking.cs).</para>
/// <para><b>Nothing is granted before both codes were typed.</b> The asker says that they were, over the encrypted connection (<see cref="FinishAsync"/>). A pairing that ends before that leaves nothing behind.</para>
/// <para><b>Whose word it is.</b> Only the person at this machine types a code here (<see cref="CodesAreThePersons"/>): they are the one who sees both screens. The code that is waited for stands on no card, as every
/// program here can read those. Nor is any other machine sent a pairing's card (<see cref="CardRow.ThisMachineOnly"/>).</para>
/// <para><b>Both ways.</b> Two nodes that other machines reach are paired both ways at once: each machine may command the other, as both windows say. That makes them one fleet, with every other machine that either is in one
/// with (NodeLan.Fleet.cs).</para>
/// </summary>
public sealed partial class NodeLan
{
    /// <summary>How long a pairing waits for the codes to be typed.</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);

    /// <summary>What an asker is told whose pilot has the person compare two codes, and not type them: it would wait for an answer that never comes.</summary>
    public const string PairsByTyping = "This node's pilot pairs in a newer way than the one that asks: update pilot there (pilot update) and ask again";

    public const string CodesAreThePersons = "the code that the other machine shows is for the person to type, who sees both screens: in pilot's window on this machine, or at a terminal here";

    // One for as long as the node runs: somebody between two machines has to be kept from trying codes until two match.
    private readonly LanPairingLimit _codesGiven = new(time);

    // The pairing that this node was asked for last, which is the open one while its ask is.
    private Pairing? _pairing;

    // The machines whose code was typed right here, by key: each is let in once it says that this machine's code was typed right over there.
    private readonly ConcurrentDictionary<string, Agreed> _agreed = new(StringComparer.Ordinal);

    // When it was last said that an ask was turned away: whoever asks decides how often that is.
    private DateTimeOffset _saidTurnedAway;

    /// <summary>How long an asker has to show its key: a program does that at once, and one that does not keeps others out.</summary>
    public static readonly TimeSpan KeyLimit = TimeSpan.FromSeconds(20);

    /// <summary>How long the node of a machine that is being paired is waited for (<see cref="FinishAsync"/>): the other one waits for the answer.</summary>
    private static readonly TimeSpan ReachLimit = TimeSpan.FromSeconds(6);

    // What asks that node who it is. A test has it say that nobody answers: there is no network to try that on.
    internal Func<NodeClient, CancellationToken, Task<NodeInfo>> AskBack { get; set; } = static (client, cancellationToken) => client.GetNodeAsync(cancellationToken);

    /// <param name="Done">What it was told when it was let in; null before.</param>
    private sealed record Agreed(string Id, string Name, bool BothWays, string Card, DateTimeOffset At, PairedBack? Done = null);

    private sealed class Pairing(string id, LanPairingAnswerer answerer, string name, bool bothWays, DateTimeOffset at)
    {
        public string Id => id;

        public DateTimeOffset At => at;

        public LanPairingAnswerer Answerer => answerer;

        /// <summary>What the asker's machine is called.</summary>
        public string Name => name;

        /// <summary>Whether this machine is to command the asker's as well.</summary>
        public bool BothWays => bothWays;

        /// <summary>Set once the asker's key is here.</summary>
        public volatile Shown? Shown;
    }

    // Not a record: what it holds is not to be printed by accident.
    private sealed class Shown(LanPairingCandidate who, string card, DateTimeOffset at)
    {
        public LanPeerKey Peer => who.Peer;

        /// <summary>The code to show here once <see cref="Entry"/> has taken the other one.</summary>
        public string Reply => PairedNode.ShowCode(who.Reply);

        public LanCodeEntry Entry { get; } = new(who.Code);

        public string Card => card;

        public DateTimeOffset At => at;
    }

    private Pairing? PairingOf(string id) => Volatile.Read(ref _pairing) is { } pairing && pairing.Id == id ? pairing : null;

    /// <summary>
    /// An ask to be paired, from the machine called <paramref name="name"/> (<see cref="MachinePrefixes"/>): its ticket with this side's first message. No card rings yet, as there is no code before the
    /// asker has shown its key (<see cref="ShowKey"/>).
    /// </summary>
    /// <param name="bothWays">Whether the two are to be paired both ways (<see cref="GrantRequest.BothWays"/>).</param>
    public async Task<ResponseEnvelope<GrantTicket>> AskPairingAsync(string? name, bool bothWays, CancellationToken cancellationToken)
    {
        name = MachinePrefixes.Normalise(name);
        if (name is null)
        {
            return ResponseEnvelope<GrantTicket>.Fail(SaysNoName);
        }
        if (Same(name, options.Machine))
        {
            return ResponseEnvelope<GrantTicket>.Fail($"This machine is called {options.Machine} as well, and a machine is known by its name: give one of the two another (pilot settings set machine)", 409);
        }
        LanDeviceKey own;
        try
        {
            own = await DeviceKeys.For(options.DataFolder).ReadOrMakeAsync(cancellationToken);
        }
        catch (DeviceKeyException ex)
        {
            return ResponseEnvelope<GrantTicket>.Fail($"This node cannot be paired with now. {ex.Message}", 500);
        }
        EndPairing();
        if (!_asks.TryOffer(name, name, out var invite))
        {
            SayTurnedAway(name);
            return AnotherWaits();
        }
        var answerer = new LanPairingAnswerer(own, _codesGiven);
        // This node does not reach out to one that asks it over SSH, which is the only way to it.
        Volatile.Write(ref _pairing, new Pairing(invite.Id, answerer, name, bothWays && !GivesTokens, time.GetUtcNow()));
        state.CloseCardsAbout(Verbs.NodeTarget, "a newer ask came", AskedKind, CardKinds.PairAsked);
        StartSweeping();
        return ResponseEnvelope<GrantTicket>.Ok(new GrantTicket { Id = invite.Id, Outcome = "pending", Commitment = answerer.Commitment });
    }

    // The person who starts a pairing on the other machine sees there that it was turned away; whoever sits here learns that somebody else's ask stands in its way.
    private void SayTurnedAway(string name)
    {
        var now = time.GetUtcNow();
        lock (_agreed)
        {
            if (now - _saidTurnedAway < CodeLifetime)
            {
                return;
            }
            _saidTurnedAway = now;
        }
        state.RaiseCard(CardBin.Handled, CardKinds.PairTurnedAway, Verbs.NodeTarget, $"{name} asked to pair and was turned away",
            $"{(_asks.Pending is { } waits ? $"An ask of {waits.Label} waits here, and one is taken at a time" : "Another ask was waiting")}. When that is not yours, refuse it, or start the pairing on this machine.", thisMachineOnly: true);
    }

    public static ResponseEnvelope<GrantTicket> AnotherWaits() => ResponseEnvelope<GrantTicket>.Fail("Another ask is waiting for this node's person; try again shortly", 409);

    /// <summary>The asker's key for the pairing <paramref name="id"/>: this node's comes back, and the card rings.</summary>
    public ResponseEnvelope<GrantTicket> ShowKey(string id, byte[] key)
    {
        if (PairingOf(id) is not { } pairing || !_asks.Seen(id))
        {
            return ResponseEnvelope<GrantTicket>.Fail("That ask is not waiting any more: ask again", 409);
        }
        if (!pairing.Answerer.TryReveal(key, out var who, out var reveal, out var why))
        {
            // The ask stands all the same: whoever sees it go by can send a key for it too, and must not end it by that.
            return why == LanRefusal.TooOften
                ? ResponseEnvelope<GrantTicket>.Fail("This node has given out as many pairing codes as it may for now; try again in a minute", 429)
                : ResponseEnvelope<GrantTicket>.Fail($"That is no key this node can pair with ({why})", 400);
        }
        var called = pairing.Name;
        var takesPlace = IsAnothers(called, who.Peer);
        // One that only commands this node takes nobody's place: whose name it is here has more than this node to it.
        if (takesPlace && !pairing.BothWays)
        {
            _asks.Withdraw(id);
            return ResponseEnvelope<GrantTicket>.Fail($"Another machine is called {called} here: give one of the two another name (pilot settings set machine), or take that one out first (pilot grants)", 409);
        }
        var card = state.RaiseCard(CardBin.Ring, CardKinds.PairAsked, Verbs.NodeTarget, $"{called} wants to pair with this machine",
            pairing.BothWays ? $"It {OneFleet(called, who.Peer.ToString())}."
                : $"It may then run any command here as {called}/… until you revoke it (pilot grants), and everything between the two is encrypted.",
            CodeChoices(id, called, $"Refuse {called}", pairing.BothWays, takesPlace),
            // Each ask rings by itself: a card that was dismissed was that ask's.
            summary: takesPlace ? HeldGrants.TakesPlace(called, bothWays: true) : null, cause: id, thisMachineOnly: true,
            pairing: new PairingRow { Name = called, Waits = true, Warning = takesPlace ? HeldGrants.TakesPlace(called, bothWays: true) : null });
        pairing.Shown = new Shown(who, card.Id, time.GetUtcNow());
        return ResponseEnvelope<GrantTicket>.Ok(new GrantTicket { Id = id, Outcome = "pending", Reveal = reveal });
    }

    // What a pairing both ways does, in the window of either machine. Not among those that stay are the machine itself, which may be paired anew, and the one that had its name.
    private string OneFleet(string called, string key)
    {
        var others = FleetNames(called, key);
        return $"makes {called}, this machine{(others.Length == 0 ? "" : $", {string.Join(", ", others)}")} and every machine that {called} is in a fleet with one fleet: each may run any command on the others, "
            + "until it is taken out (pilot grants), and everything between them is encrypted";
    }

    // What the right code does, in the line under it. Null where the table of all choices has it (ChoiceConsequences).
    private static string? ConsequenceOf(string called, bool bothWays, bool takesPlace) =>
        takesPlace ? $"Puts this {called} in the place of the one paired before, which {(bothWays ? "leaves the fleet. Each machine of the fleet may command the others." : "this machine then commands no more.")}"
        : bothWays ? "Makes one fleet of the two and of all that either is paired with: each may command the others. You see it on the nodes list."
        : null;

    /// <summary>
    /// <c>answer-grant node &lt;id&gt; code &lt;digits&gt;</c>: what the person at this machine typed from the other one's screen, for a pairing that this node was asked for or asked for itself. What came of it, or why it is
    /// refused; <c>Over</c> when the pairing has ended with that.
    /// </summary>
    /// <param name="byPerson">Whether the person at this machine typed it (<see cref="CodesAreThePersons"/>).</param>
    public async Task<(string? Error, string? Way, bool Over)> TypeAsync(string id, string typed, bool byPerson, CancellationToken cancellationToken)
    {
        if (!byPerson)
        {
            return (CodesAreThePersons, null, false);
        }
        EndPairing();
        if (id == Verbs.WaitingAsk)
        {
            if (Volatile.Read(ref _pairing) is not { Shown: not null } waits || _asks.OutcomeOf(waits.Id) != LanInviteOutcome.Pending)
            {
                return ("no machine asks to be paired with this one now: start it there (pilot connect <host:port>, or Pair on this machine's Fleet row)", null, false);
            }
            id = waits.Id;
        }
        if (AskingOf(id) is { } asking)
        {
            return await TypeReplyAsync(asking, typed, cancellationToken);
        }
        if (PairingOf(id) is not { Shown: { } shown } pairing || _asks.OutcomeOf(id) != LanInviteOutcome.Pending)
        {
            if (PairingOf(id)?.Shown is { } late && !_agreed.Values.Any(a => a.Id == id))
            {
                EndCard(late.Card, "it was over before the code was typed, so nothing was let in");
            }
            return (NotWaiting, null, true);
        }
        if (!shown.Entry.TryEnter(typed, out var left))
        {
            if (left > 0)
            {
                return (WrongCode(pairing.Name, left), null, false);
            }
            _asks.Answer(id, false);
            EndCard(shown.Card, WrongTooOften);
            return ($"{WrongTooOften}. Nothing was let in; start it again from {pairing.Name}", null, true);
        }
        if (_asks.Answer(id, true) is null)
        {
            return (NotWaiting, null, true);
        }
        EndCard(shown.Card, "the code was right");
        // One that was not finished on the other machine is left for this one: there is one card for the code to type over there.
        foreach (var (key, earlier) in _agreed)
        {
            if (earlier.Done is null && _agreed.TryRemove(new(key, earlier)))
            {
                EndCard(earlier.Card, $"a newer pairing came, with {pairing.Name}, and nothing was let in");
            }
        }
        state.CloseCardsAbout(Verbs.NodeTarget, "a newer pairing came", CardKinds.PairReply);
        var card = state.RaiseCard(CardBin.Ring, CardKinds.PairReply, Verbs.NodeTarget, $"Type {shown.Reply} on {pairing.Name}",
            $"{pairing.Name} asks for it now. Once it was typed there the two are paired; nothing is let in before that.",
            [new CardChoice { Label = "Stop the pairing", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [id, "deny"] }],
            thisMachineOnly: true, pairing: new PairingRow { Name = pairing.Name, Show = shown.Reply });
        _agreed[shown.Peer.ToString()] = new Agreed(id, pairing.Name, pairing.BothWays, card.Id, time.GetUtcNow());
        return (null, $"that is right. Now type {shown.Reply} on {pairing.Name}", false);
    }

    private const string NotWaiting = "that pairing is not waiting any more: it ended, or the code was typed";

    private const string NotAgreed = "it was stopped here, or nobody here has just typed that machine's code";

    private const string WrongTooOften = "that was the third wrong code, so the pairing is over";

    private static string WrongCode(string name, int left) =>
        $"that is not the code on {name}'s screen; {left} {(left == 1 ? "try" : "tries")} left. When it was typed as it stands there, somebody is between the two machines: stop, and pair them on another network";

    // A pairing whose code was typed right here is stopped before the other machine is let in. False when that is none, or it is in.
    private bool StopAgreed(string id)
    {
        var (key, agreed) = _agreed.FirstOrDefault(a => a.Value.Id == id && a.Value.Done is null);
        if (agreed is null || !_agreed.TryRemove(new(key, agreed)))
        {
            return false;
        }
        EndCard(agreed.Card, "stopped here, and nothing was let in");
        return true;
    }

    // Ends a pairing's card with what came of it, also when the answer that did it has closed the card already.
    private void EndCard(string card, string outcome)
    {
        if (!state.CloseCard(card, outcome, "node"))
        {
            state.NoteOutcome(card, outcome);
        }
    }

    // A machine whose codes were both right is not let in all the same. It ends the pairing with that answer, so it is over here too, and this machine's person reads why.
    private ResponseEnvelope<PairedBack> EndRefused(LanPeerKey peer, Agreed agreed, string why)
    {
        if (agreed.Done is null && _agreed.TryRemove(new(peer.ToString(), agreed)))
        {
            EndCard(agreed.Card, $"the codes were right, and this machine let nobody in: {why}. Start it again from {agreed.Name}");
        }
        return ResponseEnvelope<PairedBack>.Fail(why, 409);
    }

    /// <summary>
    /// The end of a pairing: the machine that proved <paramref name="peer"/>, whose code was typed right here, says that this machine's was typed right over there. It is let in now, and for a pairing both ways this node keeps
    /// where that machine's own is, among what its user holds for other nodes, as if they had asked from here. Only under the name it asked by. Said again, as after an answer that was lost, it is answered as before, unless the
    /// machine was taken out since.
    /// </summary>
    /// <param name="from">Where the machine comes from, which is where its node is looked for.</param>
    public async Task<ResponseEnvelope<PairedBack>> FinishAsync(LanPeerKey? peer, IPAddress? from, PairBack back, CancellationToken cancellationToken)
    {
        EndPairing();
        if (peer is null || from is null || !_agreed.TryGetValue(peer.ToString(), out var agreed) || agreed.Id != back.Id || time.GetUtcNow() - agreed.At > CodeLifetime)
        {
            return ResponseEnvelope<PairedBack>.Fail(NotAgreed, 409);
        }
        if (!Same(agreed.Name, back.Name) || agreed.BothWays && back.Port is not (>= 1 and <= 65535))
        {
            return EndRefused(peer, agreed, $"it asked as {agreed.Name}, and now it says {MachinePrefixes.Normalise(back.Name) ?? "nothing that is a name"}{(back.Port is { } port ? $", port {port}" : "")}");
        }
        await EnsureLoadedAsync(cancellationToken);
        if (agreed.Done is { } done)
        {
            return _grants.TryFind(peer, out _) ? ResponseEnvelope<PairedBack>.Ok(done) : ResponseEnvelope<PairedBack>.Fail($"{agreed.Name} was taken out here since", 409);
        }
        var (at, pairing, held) = ("", PairedNode.Held(peer, time.GetUtcNow()), new HeldGrants(_heldFile));
        string? unreached = null;
        if (agreed.BothWays && back.Port is { } listens)
        {
            at = new IPEndPoint(from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from, listens).ToString();
            (var another, unreached) = await ReachAsync(held, at, agreed.Name, pairing, cancellationToken);
            // A machine that comes over a forward of SSH seems to be at this machine's own loopback, where its node is not.
            if (another || unreached is not null && IPAddress.IsLoopback(from))
            {
                return EndRefused(peer, agreed, $"its node is not at {at}, where it comes from ({unreached})");
            }
        }
        // Reaching it takes seconds, in which it can be stopped here. From here on it cannot: whoever tries is told that it is over.
        var letIn = agreed with { Done = new PairedBack { Unreached = unreached } };
        EndPairing();
        if (!_agreed.TryUpdate(peer.ToString(), letIn, agreed))
        {
            return ResponseEnvelope<PairedBack>.Fail(NotAgreed, 409);
        }
        try
        {
            if (agreed.BothWays)
            {
                await LetInBothWaysAsync(held, agreed.Name, at, pairing, back.Host, peer, cancellationToken);
                logger?.LogInformation("lan: paired with {Node} at {Address}, both ways{Unreached}", agreed.Name, at, unreached is null ? "" : $"; not reached there yet: {unreached}");
            }
            else
            {
                await _grants.GrantAsync(agreed.Name, peer, cancellationToken);
                logger?.LogInformation("lan: paired with {Node}, which commands this one", agreed.Name);
            }
        }
        catch
        {
            // Not let in after all: it may say so again.
            _agreed.TryUpdate(peer.ToString(), agreed, letIn);
            throw;
        }
        EndCard(agreed.Card, $"{agreed.Name} is paired with this machine");
        return ResponseEnvelope<PairedBack>.Ok(letIn.Done);
    }

    // Both halves of a pairing both ways on this machine: the other one may command this node, and this node keeps where that one's is. The token that was held for it until now, if any.
    internal async Task<string?> LetInBothWaysAsync(HeldGrants held, string name, string at, string pairing, string? host, LanPeerKey peer, CancellationToken cancellationToken)
    {
        _pairedNow[peer.ToString()] = true;
        await _grants.GrantAsync(name, peer, cancellationToken);
        var token = held.SavePaired(name, at, pairing, host is not null && NodeTargets.IsHostName(host) ? host : null);
        await PairedNowAsync(cancellationToken);
        return token;
    }

    // Whether the node just paired answers at the address its machine comes from: why not, and whether something else does.
    private async Task<(bool Another, string? Unreached)> ReachAsync(HeldGrants held, string at, string name, string pairing, CancellationToken cancellationToken)
    {
        using var client = held.Connect(at, new HeldLookup(name, pairing));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ReachLimit);
        try
        {
            var says = HeldGrants.NameOf(await AskBack(client, limit.Token));
            return Same(says, name) ? (false, null) : (true, says is null ? "the one there gives no name" : $"the one there is called {says}");
        }
        catch (Exception ex) when (Unanswered(ex, cancellationToken))
        {
            return SealedRefusedException.In(ex) is { } refused ? (true, refused.Message)
                : (false, ex is OperationCanceledException ? $"nothing answered within {ReachLimit.TotalSeconds:0} s" : ex.GetBaseException().Message);
        }
    }

    private static bool Unanswered(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or IOException or JsonException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // An ask is over when its card is dismissed, which is a no, when its asker does not show a key, and when its codes are too old. So is a pairing that waits for the other machine, by a dismissal of its card or by its age.
    private void EndPairing()
    {
        var now = time.GetUtcNow();
        if (Volatile.Read(ref _pairing) is { } pairing && _asks.OutcomeOf(pairing.Id) == LanInviteOutcome.Pending)
        {
            if (pairing.Shown is { } shown && Dismissed(shown.Card))
            {
                _asks.Answer(pairing.Id, false);
            }
            else if (pairing.Shown is { } waits ? now - waits.At > CodeLifetime : now - pairing.At > KeyLimit)
            {
                _asks.Withdraw(pairing.Id);
            }
        }
        if (Volatile.Read(ref _asking) is { Over: false } asking && now - asking.At > CodeLifetime)
        {
            End(asking, $"nobody typed the code of {asking.Name} in time, so nothing was let in");
        }
        foreach (var (key, agreed) in _agreed)
        {
            if (agreed.Done is null && Dismissed(agreed.Card))
            {
                _agreed.TryRemove(new(key, agreed));
            }
            else if (now - agreed.At > CodeLifetime && _agreed.TryRemove(new(key, agreed)))
            {
                // Closed already, with what came of it, when the pairing was finished.
                state.CloseCard(agreed.Card, $"nobody typed the code on {agreed.Name} in time, so nothing was let in", "node");
            }
        }
    }

    // Not whether it is closed: a card is closed by its answer a moment before the answer is given here.
    private bool Dismissed(string card) => state.FindCard(card) is { } found && NodeState.IsPersonsDismissal(found);
}
