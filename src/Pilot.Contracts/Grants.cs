using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// A client on another machine asking this node for control (<c>POST /api/v1/grants</c>): seeing is free on the LAN,
/// a command needs a grant, and a grant needs this node's person to say yes on its card.
/// </summary>
public sealed record GrantRequest
{
    /// <summary>Who asks, as the card and every command it sends will say: <c>se2-gui</c>.</summary>
    public required string Label { get; init; }

    /// <summary>
    /// Whether the asker wants the two machines paired, so that all they say to each other is encrypted, and not a token: the ticket then comes with a
    /// <see cref="GrantTicket.Commitment"/>. A node from before the pairing does not read this, so its <see cref="NodeInfo.CanPair"/> is looked at first.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Pair { get; init; }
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
    /// <summary>The machine whose card shows the other code: <c>SE1</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The six digits.</summary>
    public required string Code { get; init; }
}

/// <summary>Where an ask stands (<c>GET /api/v1/grants/&lt;id&gt;</c>); the token comes back once, on the first read after the yes.</summary>
public sealed record GrantTicket
{
    public required string Id { get; init; }

    /// <summary>pending, accepted, declined, withdrawn, or unknown (never asked, or answered long ago).</summary>
    public required string Outcome { get; init; }

    /// <summary>The bearer token, on the first read after an acceptance; null otherwise.</summary>
    public string? Token { get; init; }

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

    public required string Label { get; init; }

    public required DateTimeOffset GrantedAt { get; init; }

    /// <summary>Whether its machine was paired, so that all it sends is encrypted; false for one with a token, which comes over SSH. Null from a node from before the pairing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Paired { get; init; }
}
