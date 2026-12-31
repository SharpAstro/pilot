using System.Buffers;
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
    public static string Of(string text) => Without(Uncoloured(text), keep: "\r\n\t");

    /// <summary><paramref name="text"/> as one row of a terminal shows it: as <see cref="Of"/> gives it, with a blank for a line end or a tab too. The text itself when nothing in it is acted on.</summary>
    public static string Row(string text) => Without(Uncoloured(text), keep: "");

    /// <summary><paramref name="text"/> on one line, <paramref name="most"/> characters at most, with one blank between words.</summary>
    public static string Line(string text, int most = 300)
    {
        var line = string.Join(' ', Without(text.Length > 4 * most ? text[..(4 * most)] : text, keep: "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length > most ? line[..most].TrimEnd() + "..." : line;
    }

    /// <summary><paramref name="text"/> as a field of one row holds it, in which a caret counts: a blank for each character that is acted on, so it is as long as it was. Of a colour the letters stay, where <see cref="Row"/> leaves out all of it. The text itself when nothing in it is acted on.</summary>
    public static string Field(string text) => Without(text, keep: "");

    /// <summary>
    /// Whether each character of <paramref name="text"/> is seen by whoever reads it, the plain blank among them. Stricter than what the others leave in: this is for a line that somebody approves by reading it, such as a command, so what
    /// has no width, what looks like a blank and is none, and what no font has a sign for are not seen here.
    /// </summary>
    public static bool IsAllSeen(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value != ' ' && (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                // Marks, letters and a symbol by their category, and drawn as nothing: joiners, fillers, the blank of braille and what picks a variant of the sign before it.
                || rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or >= 0x180B and <= 0x180F or 0x2800 or 0x3164 or 0xFFA0 or >= 0xFE00 and <= 0xFE0F or 0xFFFD or >= 0xE0100 and <= 0xE01EF))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Whether <paramref name="c"/> by itself is shown, or is a new line or a tab, and not acted on.</summary>
    public static bool Shows(char c) => c is '\n' or '\t' || !Rune.TryCreate(c, out var rune) || !Acts(rune);

    private const char Escape = '\u001b';

    private static string Uncoloured(string text) => text.Contains(Escape) ? Colours().Replace(text, "") : text;

    // A whole one, such as a build writes into its log. What is left of a half one is a character like any other here.
    [GeneratedRegex(@"\u001b\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex Colours();

    private static bool Acts(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        // The marks and embeddings of a direction, and its isolates.
        || rune.Value is 0x061C or 0x200E or 0x200F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069;

    private static string Without(string text, string keep)
    {
        // Made at the first character that does not stay: most of what goes through here has none.
        StringBuilder? plain = null;
        Span<char> units = stackalloc char[2];
        for (var at = text.AsSpan().IndexOfAnyExceptInRange(' ', '~') is >= 0 and var first ? first : text.Length; at < text.Length;)
        {
            var whole = Rune.DecodeFromUtf16(text.AsSpan(at), out var rune, out var length) == OperationStatus.Done;
            var next = at + length;
            var kept = rune.IsBmp && keep.Contains((char)rune.Value) && (rune.Value != '\r' || next < text.Length && text[next] == '\n');
            if (!whole || Acts(rune) && !kept)
            {
                (plain ??= new StringBuilder(text.Length).Append(text, 0, at)).Append(whole ? " " : rune.ToString());
            }
            else
            {
                plain?.Append(units[..rune.EncodeToUtf16(units)]);
            }
            at = next;
        }
        return plain?.ToString() ?? text;
    }
}
