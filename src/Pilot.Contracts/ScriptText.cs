using System.Globalization;
using System.Text;

namespace Pilot.Contracts;

/// <summary>One drawn row of a script: the script's own line numbers it stands for, its shown text, its length in the script and how much of it the marker replaced.</summary>
public sealed record ScriptRow(int First, int Last, string Text, int Length, int Replaced);

/// <summary>The window of a script that is shown: its rows, the lines above and below it, and how many of the script's characters it does not show.</summary>
public sealed record ScriptShown(IReadOnlyList<ScriptRow> Rows, int LinesBefore, int LinesAfter, int HiddenCharacters);

/// <summary>
/// How a script, or a line of one, is shown in words (#2127): a long encoded run stands as its kind and size, and a long line is cut with its
/// length said. It shortens what is shown only; the script a card stores and runs is never changed.
/// </summary>
public static class ScriptText
{
    /// <summary>A run of this many encoded characters or more is shown by its kind and size.</summary>
    public const int RunLength = 200;

    /// <summary>The most rows of a script shown at once.</summary>
    public const int Window = 40;

    private const int BlockLines = 4;
    private const int BlockWidth = 40;

    // A cut line is at most Head + Tail, the cut's own words and a run's marker on each side, which stays under LineLimit, so cutting it again changes nothing.
    private const int LineLimit = 260;
    private const int Head = 100;
    private const int Tail = 40;
    private const int MarkerLimit = 40;

    // Paths and identifiers have a separator every few characters; random base64 has one in 64 and base64url one in 32.
    private const int PathPiece = 16;

    /// <summary>
    /// <paramref name="text"/> with each run of <see cref="RunLength"/> or more base64, base64url or hex characters, and each block of wrapped ones,
    /// replaced by its kind and size. Every other character stays as it is.
    /// </summary>
    public static string Collapse(string? text) => string.Join('\n', RowsOf((text ?? "").Split('\n')).Select(r => r.Text));

    /// <summary><paramref name="text"/> collapsed and on one line; a long one keeps its head and its tail and says its whole length between them.</summary>
    public static string CutLine(string? text) => Cut(text).Text;

    /// <summary>A stranger's line with each character that would steer a terminal or turn the reading order written as its code.</summary>
    public static string Printable(string line) =>
        line.Any(IsSteering)
            ? string.Concat(line.Select(c => IsSteering(c) ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\\u{(int)c:X4}") : c.ToString()))
            : line;

    private static bool IsSteering(char c) =>
        c != '\t' && (char.IsControl(c)
            || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator);

    /// <summary><see cref="CutLine"/>, with how many characters of the collapsed line it left out.</summary>
    public static (string Text, int Hidden) Cut(string? text)
    {
        var line = Collapse(text);
        if (line.Contains('\n') || line.Contains('\r'))
        {
            line = string.Join(' ', line.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        if (line.Length <= LineLimit)
        {
            return (line, 0);
        }
        var head = Head;
        var tail = line.Length - Tail;
        // Neither side ends inside a run's marker or between the two halves of one character.
        if (MarkerAround(line, head) is { } first)
        {
            head = first.End;
        }
        if (MarkerAround(line, tail) is { } last)
        {
            tail = last.Start;
        }
        if (char.IsHighSurrogate(line[head - 1]))
        {
            head++;
        }
        if (char.IsLowSurrogate(line[tail]))
        {
            tail--;
        }
        var said = string.Create(CultureInfo.InvariantCulture, $"‹… line of {text?.Length ?? 0:N0} characters, cut …›");
        return (line[..head] + said + line[tail..], tail - head);
    }

    /// <summary>The first and last 1-based row of the window shown for <paramref name="count"/> rows whose row <paramref name="marked"/> is the refused one.</summary>
    public static (int First, int Last) WindowOf(int count, int? marked)
    {
        if (count <= Window)
        {
            return (1, count);
        }
        var first = Math.Clamp((marked ?? 1) - Window / 4, 1, count - Window + 1);
        return (first, first + Window - 1);
    }

    /// <summary>The window of <paramref name="script"/> round its line <paramref name="refused"/>, collapsed, keeping the script's own line numbers.</summary>
    public static ScriptShown Show(string script, int? refused)
    {
        var lines = script.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var rows = RowsOf(lines);
        var marked = refused is { } line ? rows.FindIndex(r => line >= r.First && line <= r.Last) : -1;
        var (first, last) = WindowOf(rows.Count, marked >= 0 ? marked + 1 : refused);
        var window = rows.GetRange(first - 1, last - first + 1);
        var hidden = lines.Sum(l => l.Length) - window.Sum(r => r.Length - r.Replaced);
        return new ScriptShown(window, window[0].First - 1, lines.Length - window[^1].Last, hidden);
    }

    /// <summary>The marker of one encoded run of a script, numbered so that another part of a text can name it (#2127).</summary>
    public static string Numbered(string run, int number)
    {
        var marker = Marker(string.Concat(run.Where(c => !char.IsWhiteSpace(c))));
        return string.Create(CultureInfo.InvariantCulture, $"{marker[..^1]} #{number}›");
    }

    private static (int Start, int End)? MarkerAround(string line, int at)
    {
        var open = line.LastIndexOf('‹', at - 1);
        if (open < 0)
        {
            return null;
        }
        var close = line.IndexOf('›', open);
        return close >= at && close - open < MarkerLimit ? (open, close + 1) : null;
    }

    private static List<ScriptRow> RowsOf(string[] lines)
    {
        var rows = new List<ScriptRow>(lines.Length);
        for (var i = 0; i < lines.Length;)
        {
            var end = BlockEnd(lines, i);
            var block = end - i >= BlockLines ? string.Concat(lines[i..end].Select(l => l.Trim())) : null;
            if (block is not null && !PathLike(block))
            {
                var indent = lines[i][..(lines[i].Length - lines[i].TrimStart().Length)];
                var trailing = lines[end - 1][lines[end - 1].TrimEnd().Length..];
                var length = lines[i..end].Sum(l => l.Length);
                rows.Add(new ScriptRow(i + 1, end, indent + Marker(block) + trailing, length, length - indent.Length - trailing.Length));
                i = end;
                continue;
            }
            // A block that is not encoded text (a list of paths) is taken line by line, and not looked at again from its second line.
            for (var next = Math.Max(end, i + 1); i < next; i++)
            {
                var (text, replaced) = Runs(lines[i]);
                rows.Add(new ScriptRow(i + 1, i + 1, text, lines[i].Length, replaced));
            }
        }
        return rows;
    }

    // Where the wrapped block starting at line i ends: full lines of encoded text, then a shorter last one if its padding shows it is the rest.
    private static int BlockEnd(string[] lines, int i)
    {
        var end = i;
        while (end < lines.Length && lines[end].Trim() is { Length: >= BlockWidth } full && IsEncoded(full))
        {
            end++;
        }
        if (end - i >= BlockLines && end < lines.Length && lines[end].Trim() is { Length: > 0 } rest && rest.EndsWith('=') && IsEncoded(rest))
        {
            end++;
        }
        return end;
    }

    private static (string Text, int Replaced) Runs(string line)
    {
        if (line.Length < RunLength)
        {
            return (line, 0);
        }
        var text = new StringBuilder();
        var replaced = 0;
        for (var i = 0; i < line.Length;)
        {
            if (!IsBody(line[i]))
            {
                text.Append(line[i++]);
                continue;
            }
            var end = i;
            while (end < line.Length && IsBody(line[end]))
            {
                end++;
            }
            // Only padding: an '=' inside a word, as in --data=..., ends the run, so the name before it stays.
            for (var padding = 0; padding < 2 && end < line.Length && line[end] == '='; padding++)
            {
                end++;
            }
            var run = line[i..end];
            if (run.Length >= RunLength && !PathLike(run))
            {
                text.Append(Marker(run));
                replaced += run.Length;
            }
            else
            {
                text.Append(run);
            }
            i = end;
        }
        return (text.ToString(), replaced);
    }

    private static bool IsBody(char c) => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '_' or '-';

    private static bool IsEncoded(string text)
    {
        var body = text.AsSpan().TrimEnd('=');
        if (body.IsEmpty || text.Length - body.Length > 2)
        {
            return false;
        }
        foreach (var c in body)
        {
            if (!IsBody(c))
            {
                return false;
            }
        }
        return true;
    }

    private static bool PathLike(string run)
    {
        var separators = run.Count(c => c is '/' or '_' or '-');
        return separators > 0 && run.Length / (separators + 1) < PathPiece;
    }

    private static string Marker(string run)
    {
        var kind = run.All(char.IsAsciiHexDigit) ? "hex"
            : (run.Contains('-') || run.Contains('_')) && !run.Contains('+') && !run.Contains('/') ? "base64url"
            : "base64";
        return string.Create(CultureInfo.InvariantCulture, $"‹{kind}, {run.Length:N0} characters›");
    }
}
