using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Pilot.Contracts;

/// <summary>
/// The one reading of a card id. A card has one of two shapes: the node-wide <c>c</c> and a number (<c>c12854</c>), and the
/// flight-relative flight code, then <c>c</c> and a number (<c>PIL1410c3</c>, the third card of PIL1410). A flight code is
/// letters, digits and an optional suffix a to e, so <c>TIA1611cc3</c> is the third card of TIA1611c and <c>TIA1611c3</c> of TIA1611.
/// </summary>
public static partial class CardIds
{
    /// <summary>
    /// The pattern text of a card id, for another regex to embed (no anchors, no capturing groups). Flight letters and the
    /// suffix read in either case, as flight codes are read elsewhere; the <c>c</c> is lower case.
    /// </summary>
    public const string Pattern = @"(?:[A-Za-z]+[0-9]+[a-eA-E]?)?c[0-9]+";

    /// <summary><see cref="Pattern"/> as a whole word: not inside a longer run of letters or digits.</summary>
    public const string WordPattern = @"(?<![A-Za-z0-9])" + Pattern + @"(?![A-Za-z0-9])";

    /// <summary>
    /// The pattern text of a card id in free text (prose, a code span, a terminal line): <c>c&lt;digits&gt;</c>, or a flight code in
    /// capitals (as the node writes it) then <c>c&lt;digits&gt;</c>, with no letter, digit or underscore on either side, so a lower-case
    /// hash such as <c>deadbeef1c3</c> is not an id. <see cref="Pattern"/>, which reads an id the person typed, takes either case.
    /// </summary>
    public const string FreeTextPattern = @"(?<![A-Za-z0-9_])(?:[A-Z]+[0-9]+[a-e]?)?c[0-9]+(?![A-Za-z0-9_])";

    /// <summary>The ids in free text: <see cref="FreeTextPattern"/> as a regex.</summary>
    [GeneratedRegex(FreeTextPattern, RegexOptions.CultureInvariant)]
    public static partial Regex FreeText();

    [GeneratedRegex(@"^(?<flight>[A-Za-z]+[0-9]+[a-eA-E]?)?c(?<number>[0-9]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Whole();

    /// <summary>Whether <paramref name="text"/> is exactly one card id, of either shape.</summary>
    public static bool IsCardId([NotNullWhen(true)] string? text) => TryParse(text, out _, out _);

    /// <summary>
    /// Reads <paramref name="id"/>: <paramref name="flight"/> is the flight code (as written) for a flight-relative id and null for the
    /// node-wide <c>c&lt;n&gt;</c>; <paramref name="number"/> is the count after the final <c>c</c>.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? id, out string? flight, out int number)
    {
        flight = null;
        number = 0;
        if (string.IsNullOrEmpty(id) || Whole().Match(id) is not { Success: true } m
            || !int.TryParse(m.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out number))
        {
            number = 0;
            return false;
        }
        flight = m.Groups["flight"].Success ? m.Groups["flight"].Value : null;
        return true;
    }

    /// <summary>The node-wide id of card <paramref name="number"/>: <c>c12</c>.</summary>
    public static string NodeWide(int number) => string.Create(CultureInfo.InvariantCulture, $"c{number}");

    /// <summary>The flight-relative id of card <paramref name="number"/> of flight <paramref name="code"/>: <c>PIL1410c3</c>.</summary>
    public static string ForFlight(string code, int number) => string.Create(CultureInfo.InvariantCulture, $"{code}c{number}");

    /// <summary>
    /// The order of two cards raised at the same moment: by their count when both ids are of one shape (the same flight, or both
    /// node-wide), else equal, since a number of one shape says nothing of the other's (so for same-moment cards of mixed shapes this is not a strict ordering). Use after ordering by when they were raised.
    /// </summary>
    public static int CompareWithinShape(string a, string b)
    {
        if (!TryParse(a, out var fa, out var na) || !TryParse(b, out var fb, out var nb)
            || !string.Equals(fa, fb, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        return na.CompareTo(nb);
    }
}
