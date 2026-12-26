using System.Globalization;
using System.Text;

namespace Pilot.Contracts;

/// <summary>What another machine wrote, as it may be shown: without the characters that a terminal or a window acts on in place of showing them (control characters, and those that turn the writing direction).</summary>
public static class PlainText
{
    /// <summary><paramref name="text"/> with its line ends and tabs, and a blank for every other character that would be acted on.</summary>
    public static string Of(string text) => Without(text, keep: "\r\n\t");

    /// <summary><paramref name="text"/> on one line, <paramref name="most"/> characters at most, with one blank between words.</summary>
    public static string Line(string text, int most = 300)
    {
        var line = string.Join(' ', Without(text.Length > 4 * most ? text[..(4 * most)] : text, keep: "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length > most ? line[..most].TrimEnd() + "..." : line;
    }

    private static string Without(string text, string keep)
    {
        var plain = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var acts = Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            plain.Append(acts && !(rune.IsBmp && keep.Contains((char)rune.Value)) ? " " : rune.ToString());
        }
        return plain.ToString();
    }
}
