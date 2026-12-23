using LAN.Lib;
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
/// screen. A person at another machine, reading this card there, may be reading what somebody in between made of it.</para>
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

    private sealed class Pairing(string id, LanPairingAnswerer answerer)
    {
        public string Id => id;

        public LanPairingAnswerer Answerer => answerer;

        /// <summary>Set once the asker's key is here.</summary>
        public volatile Shown? Shown;

        /// <summary>Set once the asker is granted: its ticket says accepted only then, as it connects at once.</summary>
        public volatile bool Granted;
    }

    private sealed record Shown(LanPairingCandidate Who, string Card, DateTimeOffset At);

    private Pairing? PairingOf(string id) => Volatile.Read(ref _pairing) is { } pairing && pairing.Id == id ? pairing : null;

    /// <summary>
    /// An ask to be paired, as <paramref name="label"/>: its ticket with this side's first message. No card rings yet, as there is no code before the asker has shown
    /// its key (<see cref="ShowKey"/>).
    /// </summary>
    public async Task<ResponseEnvelope<GrantTicket>> AskPairingAsync(string label, CancellationToken cancellationToken)
    {
        LanDeviceKey own;
        try
        {
            own = await DeviceKeys.For(options.DataFolder).ReadOrMakeAsync(cancellationToken);
        }
        catch (DeviceKeyException ex)
        {
            return ResponseEnvelope<GrantTicket>.Fail($"This node cannot be paired with now. {ex.Message}", 500);
        }
        label = label.Trim();
        if (!_asks.TryOffer(label, label, out var invite))
        {
            return AnotherWaits();
        }
        var answerer = new LanPairingAnswerer(own, _codesGiven);
        Volatile.Write(ref _pairing, new Pairing(invite.Id, answerer));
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
        var label = _asks.Pending?.Label ?? "a machine";
        var code = PairedNode.ShowCode(who.Code);
        var card = state.RaiseCard(CardBin.Ring, CardKinds.PairAsked, Verbs.NodeTarget, $"{label} asks to pair with this node: code {code}",
            $"The screen of {label} shows a code too. Allow it only when that is {code} as well: another one means that somebody is between the two machines, and would be let in. "
            + $"Allowing lets it run any command here as {label}/… until you revoke it (pilot grants), and everything between the two is encrypted.",
            [
                new CardChoice { Label = $"Same code: allow {label}", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [id, "allow"] },
                new CardChoice { Label = $"Refuse {label}", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [id, "deny"] },
            ]);
        pairing.Shown = new Shown(who, card.Id, time.GetUtcNow());
        return ResponseEnvelope<GrantTicket>.Ok(new GrantTicket { Id = id, Outcome = "pending", Reveal = reveal });
    }

    // The yes to a pairing: the key this node was shown is granted, over any grant it had.
    private async Task GrantAsync(Pairing pairing, Shown shown, string label, CancellationToken cancellationToken)
    {
        await _grants.GrantAsync(label, shown.Who.Peer, cancellationToken);
        pairing.Granted = true;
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
        if (!_codes.TryOffer(question.Name, question, out var asked))
        {
            return ResponseEnvelope<GrantTicket>.Fail("Another pairing waits for its answer on this machine: answer its card first", 409);
        }
        state.CloseCardsAbout(Verbs.NodeTarget, "a newer pairing came", CardKinds.PairCode);
        StartSweeping();
        var code = PairedNode.ShowCode(question.Code);
        var card = state.RaiseCard(CardBin.Ring, CardKinds.PairCode, Verbs.NodeTarget, $"Pairing with {question.Name}: does its card show {code}?",
            $"A card on {question.Name} asks its person to pair the two machines, and shows a code. When it is {code}, and it is allowed there, everything between the two is encrypted from then on. "
            + "Another code means that somebody is between them, so say no.",
            [
                new CardChoice { Label = $"Yes, it shows {code}", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [asked.Id, "same"] },
                new CardChoice { Label = "No: stop the pairing", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [asked.Id, "different"] },
            ]);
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
    public string? AnswerCode(string id, bool same, bool byPerson) =>
        same && !byPerson ? CodesAreThePersons
        : _codes.Answer(id, same) is null ? "that pairing is not waiting any more: it ended, or was answered"
        : null;
}
