using System.Globalization;
using System.Text;

namespace Pilot.Ui;

/// <summary>
/// Where a line may break in Chinese and Japanese, which put no space between their words: before and after any character of theirs, but no line begins with a
/// mark that closes or goes on with what is before it (，。）」ー っ) or ends with one that opens what comes after it (（「). The views wrap at white space,
/// so to them a whole Chinese sentence is one word: it was cut every <see cref="WrappedProse.LongWord"/> characters, which left lines half empty and began some with a comma.
/// </summary>
internal static class UnspacedText
{
    /// <summary>
    /// The characters a piece holds where it can: about as wide as an English word, so the line ends are as even and there are as many leaves to lay out. A page
    /// full of Chinese took 12 to 15 ms a frame with two, 9 to 12 with four and no less with more (1400 wide, on the CPU).
    /// </summary>
    private const int PieceLength = 4;

    // Closing punctuation, wide and plain: no line begins with it, and a piece ends after it, so the next one begins with a phrase.
    private const string Closing = "、。，．・：；？！…‥’”）〕］｝〉》」』】〟〗〙％℃" + ",.:;?!)]}%";

    // Marks that voice, repeat or lengthen what is before them, and the small kana: no line begins with one either.
    private const string Following = "゛゜ヽヾゝゞ々〻ー" + "ぁぃぅぇぉっゃゅょゎァィゥェォッャュョヮヵヶ";

    // Opening punctuation, wide and plain: no line ends with it.
    private const string Opening = "‘“（〔［｛〈《「『【〝〖〘" + "([{";

    /// <summary>Whether <paramref name="text"/> holds any character of a script written without spaces.</summary>
    public static bool In(ReadOnlySpan<char> text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsUnspaced(rune))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether a line may end after <paramref name="before"/> and the next one begin with <paramref name="after"/>, two parts of one word.</summary>
    public static bool MayBreak(ReadOnlySpan<char> before, ReadOnlySpan<char> after) =>
        Rune.DecodeLastFromUtf16(before, out var last, out _) == System.Buffers.OperationStatus.Done
        && Rune.DecodeFromUtf16(after, out var first, out _) == System.Buffers.OperationStatus.Done
        && MayBreak(last, first);

    /// <summary>
    /// <paramref name="word"/> (a text with no white space in it) in the pieces a line may break between; the pieces joined are the word, and a space after it
    /// stays with the last. A run of another script in it (a name, a number, a path) is one piece, whatever its length.
    /// </summary>
    public static IEnumerable<string> Pieces(string word)
    {
        var start = 0;
        var last = default(Rune);
        var at = 0;
        foreach (var rune in word.EnumerateRunes())
        {
            if (at > start && MayBreak(last, rune) && (at - start >= PieceLength || Holds(Closing, last) || IsUnspaced(last) != IsUnspaced(rune)))
            {
                yield return word[start..at];
                start = at;
            }
            last = rune;
            at += rune.Utf16SequenceLength;
        }
        yield return word[start..];
    }

    private static bool MayBreak(Rune last, Rune first) =>
        (IsUnspaced(last) || IsUnspaced(first))
        && !Holds(Opening, last) && !Holds(Closing, first) && !Holds(Following, first) && !Rune.IsWhiteSpace(first)
        // An accent or a variation selector belongs to the character before it.
        && Rune.GetUnicodeCategory(first) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark);

    private static bool Holds(string marks, Rune rune) => rune.IsBmp && marks.Contains((char)rune.Value);

    // Chinese characters, kana, their punctuation and the wide forms. Not Hangul: Korean puts spaces between its words.
    private static bool IsUnspaced(Rune rune) => rune.Value
        is >= 0x2E80 and <= 0x312F
        or >= 0x3190 and <= 0x9FFF
        or >= 0xF900 and <= 0xFAFF
        or >= 0xFF01 and <= 0xFF60
        or >= 0x20000 and <= 0x3FFFF;
}
