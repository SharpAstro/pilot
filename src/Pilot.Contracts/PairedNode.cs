using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using LAN.Lib;

namespace Pilot.Contracts;

/// <summary>
/// What is held for a node this machine was paired with (<see cref="HeldGrant.Token"/>): when that was, and the
/// node's public key, as <c>paired.&lt;unix seconds&gt;.p384.…</c>. It is no secret and is never sent. It says who has to be at the other end,
/// and <see cref="NodeClient.Remote(string, string?, string?, DeviceKeys?)"/> then talks to that machine encrypted and to no other.
/// <para>What a file has in its place that is none of these is the token of an older pilot, which is of no use any more (<see cref="HeldGrantFile"/>).</para>
/// <para>The time makes each pairing a text of its own, so a window that was refused sees that the node was connected again.</para>
/// </summary>
public static class PairedNode
{
    private const string Prefix = "paired.";

    /// <summary>What to hold for the node that showed <paramref name="peer"/>, paired at <paramref name="at"/>.</summary>
    public static string Held(LanPeerKey peer, DateTimeOffset at) => $"{Prefix}{at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}.{peer}";

    /// <summary>A pairing's code as every screen shows it, <c>123 456</c>: two that a person compares have to look the same.</summary>
    public static string ShowCode(string code) => code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;

    /// <summary>
    /// Whether <paramref name="held"/> is of a paired node. Asked before anything is read from it: what a newer pilot wrote is of a paired node too,
    /// which must not be talked to in the clear, or be dropped, because this one cannot read it.
    /// </summary>
    public static bool Is([NotNullWhen(true)] string? held) => held is not null && held.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The key of the paired node <paramref name="held"/> is of; false when it is of none, and for a key this pilot cannot read.</summary>
    public static bool TryRead(string? held, [NotNullWhen(true)] out LanPeerKey? peer)
    {
        peer = null;
        return Is(held) && held.IndexOf('.', Prefix.Length) is > 0 and var dot && LanPeerKey.TryParse(held[(dot + 1)..], out peer);
    }
}
