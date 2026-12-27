using System.Text;

namespace Pilot.Ui;

/// <summary>
/// A text as it is drawn: tabs as spaces to the next fourth column, and no other control character but the line feed. No face has a glyph for one, so a text
/// with a tab and a character past ASCII was looked for in every face of <see cref="WindowFonts"/>'s chain, which reads each of them whole (tens of megabytes).
/// </summary>
internal static class DrawnText
{
    private const int TabColumns = 4;

    /// <summary>
    /// As <see cref="Plain"/>, for code a person may select and use. A selection copies the text as it is drawn, and a Makefile needs its tabs: a line of ASCII
    /// alone keeps them, since no other face is asked for it, and in any other a tab is two spaces, as wide as the UI face draws the tabs of the lines beside it.
    /// </summary>
    public static string Code(string text) => Ascii.IsValid(text) ? text : Plain(text.Replace("\t", "  "));

    /// <summary><paramref name="text"/> without its control characters; the same instance where it has none.</summary>
    public static string Plain(string text)
    {
        var first = 0;
        while (first < text.Length && !Dropped(text[first]))
        {
            first++;
        }
        if (first == text.Length)
        {
            return text;
        }
        var plain = new StringBuilder(text.Length + TabColumns).Append(text, 0, first);
        // The column counts from the last line feed.
        var column = first - (text.LastIndexOf('\n', first) + 1);
        for (var i = first; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\t')
            {
                var spaces = TabColumns - column % TabColumns;
                plain.Append(' ', spaces);
                column += spaces;
            }
            else if (!Dropped(c))
            {
                plain.Append(c);
                column = c == '\n' ? 0 : column + 1;
            }
        }
        return plain.ToString();
    }

    private static bool Dropped(char c) => c != '\n' && char.IsControl(c);
}
