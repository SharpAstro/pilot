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
}

/// <summary>
/// Where the asker's own node is (<c>POST /api/v1/pair-back</c>), said over the encrypted connection once both people have said yes to a pairing that goes both ways
/// (<see cref="GrantRequest.BothWays"/>): the node that was asked keeps it, and its user commands the asker's from there as if they had paired the two from their side.
/// </summary>
public sealed record PairBack
{
    /// <summary>What it is called, <c>DE1</c>: the name on the card.</summary>
    public required string Name { get; init; }

    /// <summary>What its machine is called, which it is found by too.</summary>
    public required string Host { get; init; }

    /// <summary>The port it listens on (<see cref="NodeInfo.LanPort"/>). Its address is the one the asker comes from.</summary>
    public required int Port { get; init; }
}

/// <summary>That a <see cref="PairBack"/> was kept.</summary>
public sealed record PairedBack
{
    /// <summary>Why the asker's node could not be reached there just now; null when it was.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Unreached { get; init; }
}

/// <summary>
/// One machine of the fleet, or one that was taken out of it, as the machines of a fleet tell each other (<see cref="FleetWord"/>): a person pairs a machine with one of them, and the
/// others let it command them, and command it, on that one's word.
/// </summary>
public sealed record FleetMember
{
    /// <summary>The machine's key, which is what it is known by: it proves it on every connection.</summary>
    public required string Key { get; init; }

    /// <summary>What its node is called: <c>SE1</c>.</summary>
    public required string Name { get; init; }

    /// <summary>What the machine itself is called, which its node is found by too.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Host { get; init; }

    /// <summary>Where whoever says this last reached it (<c>host:port</c>), as a hint; empty when that is of no use to another machine.</summary>
    public string Address { get; init => field = value ?? ""; } = "";

    /// <summary>When it was paired, or taken out. Of two words on one machine the later counts.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The machine where a person did that: <c>DE1</c>.</summary>
    public required string By { get; init; }

    /// <summary>Whether it was taken out: no machine of the fleet lets it command any more, nor commands it. Null for one that is in it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Out { get; init; }
}

/// <summary>
/// Who is in the fleet, and who was taken out of it, as one of its machines knows (<c>POST /api/v1/fleet</c>, over an encrypted connection only). The machine that is told answers
/// with its own word, so that one call tells both.
/// </summary>
public sealed record FleetWord
{
    public required FleetMember[] Members { get; init; }

    /// <summary>
    /// What the machine that says this is called now. Of a machine that is known already only its own word on that is taken: a name leads to a machine, so none may give or take another's.
    /// Null in the file a node keeps this in.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Called { get; init; }
}

/// <summary>
/// The asker's half of a pairing (<c>POST /api/v1/grants/&lt;id&gt;/key</c>), LAN.Lib's message as it is: its public key, signed, in answer to the
/// <see cref="GrantTicket.Commitment"/>.
/// </summary>
public sealed record PairingKey
{
    public required byte[] Key { get; init; }
}

/// <summary>
/// A code for this machine's person to compare with the one on another machine's screen (<c>POST /api/v1/codes</c>, from this machine only): what a program
/// asks for that pairs this machine with <see cref="Name"/> and has no terminal of its own to ask in. The answer is read as a <see cref="GrantTicket"/>.
/// </summary>
public sealed record CodeQuestion
{
    /// <summary>What the machine is called whose card shows the other code: <c>SE1</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The six digits.</summary>
    public required string Code { get; init; }

    /// <summary>
    /// The key of that machine when the pairing goes both ways: the yes is then also the word of this machine's person that it may command this one
    /// (<see cref="Verbs.GrantPaired"/>). Null when only this machine is to command that one.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; init; }

    /// <summary>
    /// Whether another machine is paired here under <see cref="Name"/> already. One is found by its name, so the one that is paired now takes that one's place, and the card says so.
    /// Written only when it is so.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TakesPlace { get; init; }
}

/// <summary>Where an ask stands (<c>GET /api/v1/grants/&lt;id&gt;</c>); the token comes back once, on the first read after the yes.</summary>
public sealed record GrantTicket
{
    public required string Id { get; init; }

    /// <summary>pending, accepted, declined, withdrawn, or unknown (never asked, or answered long ago).</summary>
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

    /// <summary>The node's key, in answer to the asker's (<see cref="PairingKey"/>): with it both ends work out the code that their screens must share.</summary>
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
    /// Where a machine of this one's fleet was paired (<see cref="FleetMember.By"/>), this one or another. Taking its grant back takes it out of the fleet, on every machine of it.
    /// Null for a grant that is this machine's alone.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Fleet { get; init; }
}
