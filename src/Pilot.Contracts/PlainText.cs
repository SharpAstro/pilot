using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pilot.Contracts;

/// <summary>
/// What another machine wrote, as it may be shown: without the characters that a terminal or a window acts on in place of showing them. Those are the control characters, a carriage return that ends no line among them (what follows it is
/// written over what stands there), and the ones that turn the writing direction. Others that are not seen themselves, such as what joins two emoji to one, stay.
/// </summary>
public static partial class PlainText
{
    /// <summary><paramref name="text"/> with its line ends and tabs, without the colours of a terminal, and a blank for every other character that would be acted on.</summary>
    public static string Of(string text) => Without(text.Contains(Escape) ? Colours().Replace(text, "") : text, keep: "\r\n\t");

    /// <summary><paramref name="text"/> on one line, <paramref name="most"/> characters at most, with one blank between words.</summary>
    public static string Line(string text, int most = 300)
    {
        var line = string.Join(' ', Without(text.Length > 4 * most ? text[..(4 * most)] : text, keep: "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length > most ? line[..most].TrimEnd() + "..." : line;
    }

    /// <summary>Whether <paramref name="c"/> by itself is shown, or is a new line or a tab, and not acted on.</summary>
    public static bool Shows(char c) => c is '\n' or '\t' || !Rune.TryCreate(c, out var rune) || !Acts(rune);

    private const char Escape = '\u001b';

    // A whole one, such as a build writes into its log. What is left of a half one is a character like any other here.
    [GeneratedRegex(@"\u001b\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex Colours();

    private static bool Acts(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        // The marks and embeddings of a direction, and its isolates.
        || rune.Value is 0x061C or 0x200E or 0x200F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069;

    private static string Without(string text, string keep)
    {
        var from = 0;
        while (from < text.Length && text[from] is >= ' ' and <= '~')
        {
            from++;
        }
        // Most of what goes through here is all of that kind.
        if (from == text.Length)
        {
            return text;
        }
        var plain = new StringBuilder(text.Length).Append(text, 0, from);
        Span<char> units = stackalloc char[2];
        for (var at = from; at < text.Length;)
        {
            Rune.DecodeFromUtf16(text.AsSpan(at), out var rune, out var length);
            at += length;
            var kept = rune.IsBmp && keep.Contains((char)rune.Value) && (rune.Value != '\r' || at < text.Length && text[at] == '\n');
            if (Acts(rune) && !kept)
            {
                plain.Append(' ');
            }
            else
            {
                plain.Append(units[..rune.EncodeToUtf16(units)]);
            }
        }
        return plain.ToString();
    }
}
