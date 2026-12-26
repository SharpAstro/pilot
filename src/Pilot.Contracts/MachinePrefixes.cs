namespace Pilot.Contracts;

/// <summary>
/// What a machine is called: two letters and a number, in capitals (DE1, SL12). It is the one name a machine has: at the front of its session names, for <c>--node</c>, on the cards of a pairing, and before what its
/// user sends to another node. A machine says itself what it is called, so a name proves nothing; the key does (<see cref="PairedNode"/>). The form is this narrow, and no machine is shown under anything else, so that a
/// name can say nothing but a name: the code of a pairing has six digits, and a name has room for three.
/// </summary>
public static class MachinePrefixes
{
    /// <summary>How many digits the number has at most.</summary>
    public const int MostDigits = 3;

    /// <summary>The form of a name, as a refusal says it.</summary>
    public const string Form = "two letters and a number of up to three digits, as in DE1";

    /// <summary><paramref name="value"/> in capitals when it has the form of a name, else null.</summary>
    public static string? Normalise(string? value) =>
        value is { Length: >= 3 and <= 2 + MostDigits } v && char.IsAsciiLetter(v[0]) && char.IsAsciiLetter(v[1]) && v[2..].All(char.IsAsciiDigit)
            ? v.ToUpperInvariant()
            : null;

    /// <summary>Whether <paramref name="host"/> can be a computer's own name (<see cref="NodeInfo.MachineName"/>), which its node can be asked for by as well. It goes into lists and is said by the machine itself.</summary>
    public static bool IsHostName(string host) => host.Length is > 0 and <= 255 && host.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>
    /// The computer's own name that a machine says before the two are paired, as it is shown beside its short one: in the form of one, and with fewer digits than the code of a pairing, so that it cannot say one; else empty.
    /// </summary>
    public static string ShownHost(string? host) => host is { Length: <= 63 } && IsHostName(host) && host.Count(char.IsDigit) < CodeDigits ? host : "";

    private const int CodeDigits = 6;

    /// <summary>
    /// What a machine announces itself as, its name and its computer's (<c>SE1 DESKTOP-7</c>), as it is shown: each of the two when it has the form of one (<see cref="Normalise"/>, <see cref="ShownHost"/>). Null when neither has.
    /// </summary>
    public static string? Shown(string? announced)
    {
        string[] parts = announced?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var name = parts is [var first, ..] ? Normalise(first) : null;
        var host = (name is null ? parts : parts[1..]) is [var only] ? ShownHost(only) : "";
        return name is null ? host.Length > 0 ? host : null : $"{name} {host}".TrimEnd();
    }

    /// <summary>The first two letters of the machine's own name and 1 (SEB-SURFACE SE1), or PC1 for a name with fewer.</summary>
    public static string FromName(string machineName)
    {
        var letters = new string([.. machineName.Where(char.IsAsciiLetter).Take(2).Select(char.ToUpperInvariant)]);
        return (letters.Length == 2 ? letters : "PC") + "1";
    }
}
