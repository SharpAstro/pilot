using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// A client on another machine asking this node to be let in (<c>POST /api/v1/grants</c>): to see what goes on here and to command it
/// needs a grant, and a grant needs this node's person to say yes on its card.
/// </summary>
public sealed record GrantRequest
{
    /// <summary>
    /// What the asker's machine is called (<see cref="MachinePrefixes"/>, <c>DE1</c>), as the card says it and every command that comes from there. Said in the clear, and taken in that form only.
    /// Null from a pilot that said something else here, which is told to update.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>
    /// Whether the asker wants the two machines paired, so that all they say to each other is encrypted, and not a token: the ticket then comes with a
    /// <see cref="GrantTicket.Commitment"/>. A node from before the pairing does not read this, so its <see cref="NodeInfo.CanPair"/> is looked at first.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Pair { get; init; }

    /// <summary>
    /// Whether the pairing is to go both ways: each of the two machines may then command the other. The asker says its <see cref="Name"/> once more over the encrypted connection then
    /// (<see cref="PairBack.Name"/>). Null when only the asker is to command.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? BothWays { get; init; }

    /// <summary>
    /// The asker's <see cref="NodeWire.Version"/>, with <see cref="Pair"/>: two machines pair in one way only, so an asker from before <see cref="NodeWire.PairsByTyping"/>, which says none, is told to update.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Wire { get; init; }
}

/// <summary>
/// The end of a pairing (<c>POST /api/v1/pair-back</c>), said by the asker over the encrypted connection once the code of each machine was typed right on the other: only now the node that was asked lets it in, and for a
/// pairing that goes both ways (<see cref="GrantRequest.BothWays"/>) it keeps where the asker's own node is, as if its user had paired the two from their side.
/// </summary>
public sealed record PairBack
{
    /// <summary>The ask this ends (<see cref="GrantTicket.Id"/>).</summary>
    public required string Id { get; init; }

    /// <summary>What the asker's machine is called, <c>DE1</c>: the name it asked by.</summary>
    public required string Name { get; init; }

    /// <summary>What its machine is called, which it is found by too.</summary>
    public required string Host { get; init; }

    /// <summary>The port its node listens on (<see cref="NodeInfo.LanPort"/>), for a pairing that goes both ways; null for one way. Its address is the one the asker comes from.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Port { get; init; }
}

/// <summary>That the node that was asked has let the asker in (<see cref="PairBack"/>).</summary>
public sealed record PairedBack
{
    /// <summary>Why the asker's node could not be reached just now, of a pairing that goes both ways; null when it was.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Unreached { get; init; }
}

/// <summary>
/// What the machines of a fleet tell each other (<c>POST /api/v1/fleet</c>, over an encrypted connection only): each says whom it was paired with itself, and which machines were taken out as far as it knows. Who is in the
/// fleet each works out from that (the node's <c>FleetRoll</c>). The machine that is told answers with its own word, so that one call tells both.
/// </summary>
public sealed record FleetWord
{
    /// <summary>The machines that a person paired with the one that says this, both ways. Of nobody else's pairings is it believed.</summary>
    public required FleetPairing[] Paired { get; init; }

    /// <summary>The machines that were taken out, on whichever machine a person did it.</summary>
    public required FleetRemoval[] TakenOut { get; init; }

    /// <summary>What time it is by the clock of the machine that says this. The dates of one whose clock is days off say nothing.</summary>
    public DateTimeOffset? Now { get; init; }

    /// <summary>
    /// What the machine that says this is called now. Of a machine that is known already only its own word on that is taken: a name leads to a machine, so none may give or take another's.
    /// Null to a machine that is not in the fleet.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Called { get; init; }
}

/// <summary>A machine that the one that says this was paired with (<see cref="FleetWord.Paired"/>).</summary>
public sealed record FleetPairing
{
    /// <summary>The other machine's key, which is what it is known by: it proves it on every connection.</summary>
    public required string Key { get; init; }

    /// <summary>What it is called: <c>SE1</c>.</summary>
    public required string Name { get; init; }

    /// <summary>What its computer is called, which its node is found by too.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Host { get; init; }

    /// <summary>Where it was reached last (<c>host:port</c>), as a hint; empty when that is of no use to another machine.</summary>
    public string Address { get; init => field = value ?? ""; } = "";

    /// <summary>When the two were paired, by the clock of the one that says this.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The removals of the other machine that the one that says this knew of as a person paired the two (<see cref="FleetRemoval.Ids"/>). They are from before that, and any other ends the pairing.</summary>
    public string[] Knew { get; init => field = value ?? []; } = [];

    /// <summary>The removals of the machine that says this which the pairing holds against, in the same way: those it knew of then, and those that others were told of by one that is out.</summary>
    public string[] Stands { get; init => field = value ?? []; } = [];
}

/// <summary>A machine that was taken out of the fleet (<see cref="FleetWord.TakenOut"/>): no machine of it lets that one command any more, nor commands it, until a person pairs it again.</summary>
public sealed record FleetRemoval
{
    public required string Key { get; init; }

    /// <summary>What it was called.</summary>
    public required string Name { get; init; }

    /// <summary>When that was, by the clock of the machine where a person did it.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>What it goes by, made where a person did it and passed on by each: a pairing that did not know of it (<see cref="FleetPairing.Knew"/>) does not count any more. More than one when a machine was taken out more than once.</summary>
    public string[] Ids { get; init => field = value ?? []; } = [];

    /// <summary>The machine where a person did it: <c>DE1</c>.</summary>
    public required string By { get; init; }

    /// <summary>
    /// The keys of the machines it came by to the one that says this, in that order: each adds the one it heard it from. So whoever says it falsely stands in it wherever it is told. Empty when a person did it on the one that
    /// says this.
    /// </summary>
    public string[] Via { get; init => field = value ?? []; } = [];
}

/// <summary>
/// The asker's half of a pairing (<c>POST /api/v1/grants/&lt;id&gt;/key</c>), LAN.Lib's message as it is: its public key, signed, in answer to the
/// <see cref="GrantTicket.Commitment"/>.
/// </summary>
public sealed record PairingKey
{
    public required byte[] Key { get; init; }
}

/// <summary>Where an ask stands (<c>GET /api/v1/grants/&lt;id&gt;</c>); the token comes back once, on the first read after the yes.</summary>
public sealed record GrantTicket
{
    public required string Id { get; init; }

    /// <summary>pending, accepted, declined, withdrawn, or unknown (never asked, or answered long ago). A pairing is accepted once the asker's code was typed right there; it is let in later (<see cref="PairBack"/>).</summary>
    public required string Outcome { get; init; }

    /// <summary>The bearer token, on the first read after an acceptance; null otherwise.</summary>
    public string? Token { get; init; }

    /// <summary>
    /// The id of the card that an ask for a token rang (<c>c12</c>), in the answer to that ask, so that whoever asks over SSH can answer it over there. Null for a pairing, whose card is only for
    /// the person at the node, and from an older node.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Card { get; init; }

    /// <summary>The first message of a pairing, in answer to an ask with <see cref="GrantRequest.Pair"/>: it holds the node to the key it will show.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Commitment { get; init; }

    /// <summary>The node's key, in answer to the asker's (<see cref="PairingKey"/>): with it both ends work out the two codes, each of which one shows and the other has typed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Reveal { get; init; }
}

/// <summary>A grant this node has given (<c>GET /api/v1/grants</c>, from this machine only): who, and since when; never its token.</summary>
public sealed record GrantInfo
{
    public required string Id { get; init; }

    /// <summary>What the machine is called that was let in, <c>SE1</c>.</summary>
    [JsonPropertyName("label")]
    public required string Name { get; init; }

    public required DateTimeOffset GrantedAt { get; init; }

    /// <summary>Whether its machine was paired, so that all it sends is encrypted; false for one with a token, which comes over SSH. Null from a node from before the pairing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Paired { get; init; }

    /// <summary>The key of a machine that was paired, by which what is held here for its node is known to be of the same one; null for a token.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; init; }

    /// <summary>
    /// The machine that one of this one's fleet was paired with, this one or another. Taking its grant back takes it out of the fleet, on every machine of it.
    /// Null for a grant that is this machine's alone.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Fleet { get; init; }

    /// <summary>The machines that are in the fleet through this one alone, by name: they go with it. Null when there is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Along { get; init; }
}
