using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Pairing (LAN.Lib's): another machine and this one show each other their keys, each works out the same six digits from them, and a person sees on both screens
/// that they are the same. From then on the two talk encrypted (<see cref="SealedLan"/>), each knowing the other by its key, over any network.
/// <para><b>This node is asked</b> (<see cref="AskPairingAsync"/>, <see cref="ShowKey"/>): the ask is one of <see cref="_asks"/> like one for a token, and its card
/// rings once there is a code.</para>
/// <para><b>This machine asks</b> another: the program that does it works out the code itself, and where it has no terminal of its own its question rings here
/// (<see cref="AskCode"/>).</para>
/// <para><b>Whose word it is.</b> Only the person at this machine says that two codes are the same (<see cref="CodesAreThePersons"/>). An assistant does not see the other
/// screen. A person at another machine would read there what somebody in between may have made of the card, so no other machine is sent it (<see cref="CardRow.ThisMachineOnly"/>).</para>
/// <para><b>Both ways.</b> Two nodes that other machines reach are paired both ways at once: each machine may command the other, as both cards say. The asker's node grants the
/// asked machine's key (<see cref="GrantPairedAsync"/>), and the asked node keeps where the asker's is (<see cref="KeepWayBackAsync"/>), as each would have if the other had asked. That
/// makes them one fleet, with every other machine that either is in one with (NodeLan.Fleet.cs).</para>
/// </summary>
public sealed partial class NodeLan
{
    /// <summary>How long a pairing waits once its code is shown.</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);

    public const string CodesAreThePersons = "whether the two codes are the same is for the person to say who sees both screens: press it on the card, on this machine";

    // What this machine's person is asked about pairings this machine asked for, and the card that asks it; the asks of others are _asks.
    private readonly LanInvites<CodeQuestion> _codes = new(time, PresenceLapse);
    private string? _codeCard;

    // One for as long as the node runs: somebody between two machines has to be kept from trying codes until two match.
    private readonly LanPairingLimit _codesGiven = new(time);

    // The pairing asked for last, which is the open one while its ask is.
    private Pairing? _pairing;

    // The machines allowed here a pairing both ways, by key: each may say once where its own node is.
    private readonly ConcurrentDictionary<string, WayBack> _waysBack = new(StringComparer.Ordinal);

    // The keys that this machine's person said the code of, on a card here, for a pairing both ways, and when: whoever asked for it, an assistant too, may have them granted.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _compared = new(StringComparer.Ordinal);

    /// <summary>How long the node of a machine that was just paired is waited for (<see cref="KeepWayBackAsync"/>): its program waits for the answer.</summary>
    private static readonly TimeSpan ReachLimit = TimeSpan.FromSeconds(6);

    // What asks that node who it is. A test has it say that nobody answers: there is no network to try that on.
    internal Func<NodeClient, CancellationToken, Task<NodeInfo>> AskBack { get; set; } = static (client, cancellationToken) => client.GetNodeAsync(cancellationToken);

    private sealed record WayBack(string Name, DateTimeOffset At);

    private sealed class Pairing(string id, LanPairingAnswerer answerer, string name, bool bothWays)
    {
        public string Id => id;

        public LanPairingAnswerer Answerer => answerer;

        /// <summary>What the asker's machine is called.</summary>
        public string Name => name;

        /// <summary>Whether this machine is to command the asker's as well.</summary>
        public bool BothWays => bothWays;

        /// <summary>Set once the asker's key is here.</summary>
        public volatile Shown? Shown;

        /// <summary>Set once the asker is granted: its ticket says accepted only then, as it connects at once.</summary>
        public volatile bool Granted;
    }

    private sealed record Shown(LanPairingCandidate Who, string Card, DateTimeOffset At);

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
        if (!_asks.TryOffer(name, name, out var invite))
        {
            return AnotherWaits();
        }
        var answerer = new LanPairingAnswerer(own, _codesGiven);
        // This node does not reach out to one that asks it over SSH, which is the only way to it.
        Volatile.Write(ref _pairing, new Pairing(invite.Id, answerer, name, bothWays && !GivesTokens));
        state.CloseCardsAbout(Verbs.NodeTarget, "a newer ask came", AskedKind, CardKinds.PairAsked);
        StartSweeping();
        return ResponseEnvelope<GrantTicket>.Ok(new GrantTicket { Id = invite.Id, Outcome = "pending", Commitment = answerer.Commitment });
    }

    public static ResponseEnvelope<GrantTicket> AnotherWaits() => ResponseEnvelope<GrantTicket>.Fail("Another ask is waiting for this node's person; try again shortly", 409);

    /// <summary>The asker's key for the pairing <paramref name="id"/>: this node's comes back, and the card with the code rings.</summary>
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
        var code = PairedNode.ShowCode(who.Code);
        // The code comes first, and is on the button: what the person has to compare stands before all else.
        var card = state.RaiseCard(CardBin.Ring, CardKinds.PairAsked, Verbs.NodeTarget, $"Code {code}: {called} asks to pair with this node",
            $"The screen of {called} shows a code too. Allow it only when that is {code} as well: another one means that somebody is between the two machines, and would be let in. "
            + (pairing.BothWays
                ? $"Allowing {OneFleet(called, who.Peer.ToString())}."
                : $"Allowing lets it run any command here as {called}/… until you revoke it (pilot grants), and everything between the two is encrypted."),
            [
                new CardChoice { Label = $"It shows {code} too: {(pairing.BothWays ? "pair with" : "allow")} {called}", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [id, "allow"],
                    Consequence = ConsequenceOf(called, pairing.BothWays, takesPlace) },
                new CardChoice { Label = $"Refuse {called}", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [id, "deny"] },
            ],
            // The windows show a summary whole, and fold the text above after three lines.
            summary: takesPlace ? $"{HeldGrants.TakesPlace(called, bothWays: true)}\nSay yes only when the screen of {called} shows {code} too." : null, thisMachineOnly: true);
        pairing.Shown = new Shown(who, card.Id, time.GetUtcNow());
        return ResponseEnvelope<GrantTicket>.Ok(new GrantTicket { Id = id, Outcome = "pending", Reveal = reveal });
    }

    // What a pairing both ways does, on the card of either machine. Not among those that stay are the machine itself, which may be paired anew, and the one that had its name.
    private string OneFleet(string called, string key)
    {
        var others = FleetNames(called, key);
        return $"makes {called}, this machine{(others.Length == 0 ? "" : $", {string.Join(", ", others)}")} and every machine that {called} is in a fleet with one fleet: each may run any command on the others, "
            + "until it is taken out (pilot grants), and everything between them is encrypted";
    }

    // What a yes does, in the line under it. Null where the table of all choices has it (ChoiceConsequences).
    private static string? ConsequenceOf(string called, bool bothWays, bool takesPlace) =>
        takesPlace ? $"Puts this {called} in the place of the one paired before, which {(bothWays ? "leaves the fleet. Each machine of the fleet may command the others." : "this machine then commands no more.")}"
        : bothWays ? "Makes one fleet of the two and of all that either is paired with: each may command the others. You see it on the nodes list."
        : null;

    // The yes to a pairing: the key this node was shown is granted, over any grant it had.
    private async Task GrantAsync(Pairing pairing, Shown shown, CancellationToken cancellationToken)
    {
        if (pairing.BothWays)
        {
            var key = shown.Who.Peer.ToString();
            _pairedNow[key] = true;
            _waysBack[key] = new WayBack(pairing.Name, time.GetUtcNow());
        }
        await _grants.GrantAsync(pairing.Name, shown.Who.Peer, cancellationToken);
        pairing.Granted = true;
    }

    /// <summary>
    /// The way back of a pairing that goes both ways: the machine that proved <paramref name="peer"/>, just allowed here, says where its own node is, and this node keeps that among
    /// what its user holds for other nodes, as if they had asked from here. Once for each yes, and only under the name that was on the card. What is held is found by its name, so
    /// under another one that machine would get the commands that are meant for a third.
    /// </summary>
    /// <param name="from">Where the machine comes from, which is where its node is looked for.</param>
    public async Task<ResponseEnvelope<PairedBack>> KeepWayBackAsync(LanPeerKey? peer, IPAddress? from, PairBack back, CancellationToken cancellationToken)
    {
        if (peer is null || from is null || !_waysBack.TryRemove(peer.ToString(), out var way) || time.GetUtcNow() - way.At > CodeLifetime)
        {
            return ResponseEnvelope<PairedBack>.Fail("nobody here has just allowed that machine a pairing both ways", 409);
        }
        if (!Same(way.Name, back.Name) || back.Port is < 1 or > 65535)
        {
            return ResponseEnvelope<PairedBack>.Fail($"the card here said that it is {way.Name}, and now it says {MachinePrefixes.Normalise(back.Name) ?? "nothing that is a name"}, port {back.Port}", 409);
        }
        var at = new IPEndPoint(from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from, back.Port).ToString();
        var pairing = PairedNode.Held(peer, time.GetUtcNow());
        var held = new HeldGrants(_heldFile);
        var (another, unreached) = await ReachAsync(held, at, way.Name, pairing, cancellationToken);
        // A machine that comes over a forward of SSH seems to be at this machine's own loopback, where its node is not.
        if (another || unreached is not null && IPAddress.IsLoopback(from))
        {
            return ResponseEnvelope<PairedBack>.Fail($"its node is not at {at}, where it comes from ({unreached})", 409);
        }
        held.SavePaired(way.Name, at, pairing, NodeTargets.IsHostName(back.Host) ? back.Host : null);
        await PairedNowAsync(cancellationToken);
        logger?.LogInformation("lan: paired with {Node} at {Address}, both ways{Unreached}", way.Name, at, unreached is null ? "" : $"; not reached there yet: {unreached}");
        return ResponseEnvelope<PairedBack>.Ok(new PairedBack { Unreached = unreached });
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
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return SealedRefusedException.In(ex) is { } refused ? (true, refused.Message)
                : (false, ex is OperationCanceledException ? $"nothing answered within {ReachLimit.TotalSeconds:0} s" : ex.GetBaseException().Message);
        }
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>grant-paired node &lt;key&gt; &lt;name&gt;</c>, from the program on this machine that paired it with another, both ways: the machine with that key, called that, may command this node.
    /// Null when done, else why not.
    /// </summary>
    /// <param name="byPerson">Whether the person at this machine sent it. An assistant may as well, for a key whose code the person said was the same, on the card here (<see cref="AskCode"/>).</param>
    public async Task<string?> GrantPairedAsync(string key, string name, bool byPerson, CancellationToken cancellationToken)
    {
        if (!LanPeerKey.TryParse(key, out var peer))
        {
            return "that is no key of a machine that this pilot can read";
        }
        if (MachinePrefixes.Normalise(name) is not { } called || Same(called, options.Machine))
        {
            return $"a machine is called by {MachinePrefixes.Form}, and by another name than this one";
        }
        var compared = _compared.TryRemove(peer.ToString(), out var at) && time.GetUtcNow() - at <= CodeLifetime;
        if (!byPerson && !compared)
        {
            return CodesAreThePersons;
        }
        await EnsureLoadedAsync(cancellationToken);
        _pairedNow[peer.ToString()] = true;
        await _grants.GrantAsync(called, peer, cancellationToken);
        await PairedNowAsync(cancellationToken);
        return null;
    }

    // Under a pairing the ask is over when its card is dismissed, which is a no, and when its code is too old.
    private void EndPairing()
    {
        if (Volatile.Read(ref _pairing) is not { Shown: { } shown } pairing || _asks.OutcomeOf(pairing.Id) != LanInviteOutcome.Pending)
        {
            return;
        }
        if (Dismissed(shown.Card))
        {
            _asks.Answer(pairing.Id, false);
        }
        else if (time.GetUtcNow() - shown.At > CodeLifetime)
        {
            _asks.Withdraw(pairing.Id);
        }
    }

    // Not whether it is closed: a card is closed by its answer a moment before the answer is given here.
    private bool Dismissed(string card) => state.FindCard(card) is { } found && NodeState.IsPersonsDismissal(found);

    /// <summary>
    /// Asks this machine's person whether the machine named in <paramref name="question"/> shows the same code: a card here, answered on this machine. One question at a time,
    /// and only while whoever asked reads its ticket, as with an ask from another machine.
    /// </summary>
    public ResponseEnvelope<GrantTicket> AskCode(CodeQuestion question)
    {
        if (question.Key is { } key && !LanPeerKey.TryParse(key, out _))
        {
            return ResponseEnvelope<GrantTicket>.Fail("That is no key of a machine that this node can read");
        }
        var digits = question.Code.Replace(" ", "", StringComparison.Ordinal);
        if (MachinePrefixes.Normalise(question.Name) is not { } called || digits.Length != 6 || !digits.All(char.IsAsciiDigit))
        {
            return ResponseEnvelope<GrantTicket>.Fail($"A question about a code has a machine's name ({MachinePrefixes.Form}) and six digits");
        }
        question = question with { Name = called, Code = digits };
        if (!_codes.TryOffer(called, question, out var asked))
        {
            return ResponseEnvelope<GrantTicket>.Fail("Another pairing waits for its answer on this machine: answer its card first", 409);
        }
        state.CloseCardsAbout(Verbs.NodeTarget, "a newer pairing came", CardKinds.PairCode);
        StartSweeping();
        var code = PairedNode.ShowCode(question.Code);
        var card = state.RaiseCard(CardBin.Ring, CardKinds.PairCode, Verbs.NodeTarget, $"Pairing with {question.Name}: does its card show {code}?",
            $"A card on {question.Name} asks its person to pair the two machines, and shows a code. When it is {code}, and it is allowed there, "
            + (question.Key is null ? "everything between the two is encrypted from then on" : $"that {OneFleet(question.Name, question.Key)}")
            + ". Another code means that somebody is between them, so say no.",
            [
                new CardChoice { Label = $"Yes, it shows {code}", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [asked.Id, "same"],
                    Consequence = ConsequenceOf(question.Name, question.Key is not null, question.TakesPlace) },
                new CardChoice { Label = "No: stop the pairing", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [asked.Id, "different"] },
            ], summary: question.TakesPlace ? HeldGrants.TakesPlace(question.Name, question.Key is not null) : null, thisMachineOnly: true);
        Volatile.Write(ref _codeCard, card.Id);
        return ResponseEnvelope<GrantTicket>.Ok(new GrantTicket { Id = asked.Id, Outcome = "pending" });
    }

    /// <summary>What this machine's person said of the code <paramref name="id"/> asks about; a card that was dismissed is a no.</summary>
    public GrantTicket CodeTicket(string id)
    {
        if (_codes.Seen(id) && Volatile.Read(ref _codeCard) is { } card && Dismissed(card))
        {
            _codes.Answer(id, false);
        }
        return new GrantTicket { Id = id, Outcome = _codes.OutcomeOf(id).ToString().ToLowerInvariant() };
    }

    /// <summary>Nobody waits for the answer to <paramref name="id"/> any more: the other machine said no, or whoever asked stopped.</summary>
    public void WithdrawCode(string id)
    {
        if (_codes.Withdraw(id))
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "the pairing ended", CardKinds.PairCode);
        }
    }

    /// <summary><c>answer-grant node &lt;id&gt; same|different</c>, from this machine: null when done, else why not.</summary>
    public string? AnswerCode(string id, bool same, bool byPerson)
    {
        if (same && !byPerson)
        {
            return CodesAreThePersons;
        }
        if (_codes.Answer(id, same) is not { } asked)
        {
            return "that pairing is not waiting any more: it ended, or was answered";
        }
        if (same && LanPeerKey.TryParse(asked.Payload.Key, out var peer))
        {
            _compared[peer.ToString()] = time.GetUtcNow();
        }
        return null;
    }
}
