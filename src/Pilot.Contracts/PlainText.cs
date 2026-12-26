using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pilot.Contracts;

/// <summary>What another machine wrote, as it may be shown: without the characters that a terminal or a window acts on in place of showing them (control characters, and those that turn the writing direction).</summary>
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

    /// <summary>Whether <paramref name="c"/> by itself is shown, or is a line end or a tab, and not acted on.</summary>
    public static bool Shows(char c) => c is '\r' or '\n' or '\t' || !Acts(char.GetUnicodeCategory(c));

    private const char Escape = '\u001b';

    // A whole one, such as a build writes into its log. What is left of a half one is a character like any other here.
    [GeneratedRegex(@"\u001b\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex Colours();

    private static bool Acts(UnicodeCategory category) =>
        category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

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
        foreach (var rune in text.AsSpan(from).EnumerateRunes())
        {
            if (Acts(Rune.GetUnicodeCategory(rune)) && !(rune.IsBmp && keep.Contains((char)rune.Value)))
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
