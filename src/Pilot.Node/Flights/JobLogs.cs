using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The end of a job's log, for the Background tasks page: read from its last <see cref="JobLog.ByteLimit"/> bytes, so a
/// suite's megabytes are never read whole, while the job may still be writing it.
/// </summary>
public static class JobLogs
{
    /// <summary>The log at <paramref name="path"/>'s last lines, or null when there is no such file (a job still queued).</summary>
    public static JobLog? Tail(string path, int lineLimit = JobLog.LineLimit, int byteLimit = JobLog.ByteLimit)
    {
        FileStream stream;
        try
        {
            // ReadWrite: the job's writer holds it open, appending.
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        using (stream)
        {
            var length = stream.Length;
            var start = Math.Max(0, length - byteLimit);
            stream.Position = start;
            var buffer = new byte[length - start];
            stream.ReadExactly(buffer);
            var text = Encoding.UTF8.GetString(buffer).ReplaceLineEndings("\n");
            var lines = text.Split('\n').ToList();
            // Read from the middle of the file, the first line is a part of one: it goes.
            var clipped = start > 0;
            if (clipped && lines.Count > 0)
            {
                lines.RemoveAt(0);
            }
            // The line the writer ended last, with its newline, leaves an empty last piece.
            if (lines.Count > 0 && lines[^1].Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }
            if (lines.Count > lineLimit)
            {
                lines.RemoveRange(0, lines.Count - lineLimit);
                clipped = true;
            }
            return new JobLog { Lines = [.. lines], Length = length, Clipped = clipped };
        }
    }

    /// <summary>How many lines a whole-log read sends at most.</summary>
    public const int WholeLineCap = 5000;

    /// <summary>How many bytes a whole-log read sends at most.</summary>
    public const int WholeByteCap = 1024 * 1024;

    /// <summary>
    /// The whole log at <paramref name="path"/>, or with <paramref name="grep"/> only the lines matching it as <c>&lt;n&gt;: text</c>,
    /// each with <paramref name="context"/> lines around it (<c>&lt;n&gt;- text</c>, groups split by <c>--</c>). Bounded by
    /// <paramref name="lineCap"/> lines and <paramref name="byteCap"/> bytes of text; when it clips, <see cref="JobLog.Note"/> says what
    /// it shows of how much, and how to narrow. A single line longer than <paramref name="byteCap"/> is cut at the cap and marked, so
    /// the answer is never empty. Null when there is no such file. A pure function over the file: the job's writer may still hold it.
    /// The file is streamed line by line and only what is sent is kept (#1730 review: a suite's megabytes are never held whole); a
    /// whole-log read past its cap only counts the rest's lines, for the total.
    /// </summary>
    public static JobLog? Read(string path, System.Text.RegularExpressions.Regex? grep = null, int context = 0, int lineCap = WholeLineCap, int byteCap = WholeByteCap)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        using (stream)
        {
            var length = stream.Length;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var shown = new List<string>();
            var bytes = 0;
            // Full: a line was left out for the caps, so nothing more is kept, only counted.
            var full = false;
            // The number of the first line cut at the byte cap, if any.
            int? cut = null;

            bool Keep(string text, int number)
            {
                if (full)
                {
                    return false;
                }
                var size = Encoding.UTF8.GetByteCount(text) + 1;
                var wasCut = size > byteCap;
                if (wasCut)
                {
                    text = Cut(text, byteCap);
                    size = Encoding.UTF8.GetByteCount(text) + 1;
                }
                if (shown.Count >= lineCap || bytes + size > byteCap)
                {
                    full = true;
                    return false;
                }
                if (wasCut)
                {
                    cut ??= number;
                }
                shown.Add(text);
                bytes += size;
                return true;
            }

            var notes = new List<string>();
            if (grep is null)
            {
                var total = 0;
                while (!full && reader.ReadLine() is { } line)
                {
                    total++;
                    Keep(line, total);
                }
                if (full)
                {
                    total += CountRest(reader);
                    notes.Add($"showing the first {shown.Count} of {total} lines; narrow it with --grep <regex> and -C <n>");
                }
            }
            else
            {
                context = Math.Max(0, context);
                var before = new Queue<(int Number, string Text)>();
                var after = 0;
                var lastShown = 0;
                var matches = 0;
                var matchesShown = 0;
                var number = 0;
                while (reader.ReadLine() is { } line)
                {
                    number++;
                    if (grep.IsMatch(line))
                    {
                        matches++;
                        if (!full)
                        {
                            var first = before.Count > 0 ? before.Peek().Number : number;
                            if (context > 0 && lastShown > 0 && first > lastShown + 1)
                            {
                                Keep("--", 0);
                            }
                            foreach (var (n, text) in before)
                            {
                                if (Keep($"{n}- {text}", n))
                                {
                                    lastShown = n;
                                }
                            }
                            if (Keep($"{number}: {line}", number))
                            {
                                lastShown = number;
                                matchesShown++;
                            }
                        }
                        before.Clear();
                        after = context;
                    }
                    else if (after > 0)
                    {
                        after--;
                        if (Keep($"{number}- {line}", number))
                        {
                            lastShown = number;
                        }
                    }
                    else if (context > 0)
                    {
                        before.Enqueue((number, line));
                        if (before.Count > context)
                        {
                            before.Dequeue();
                        }
                    }
                }
                if (full)
                {
                    // A group separator with nothing after it says nothing.
                    if (shown.Count > 0 && shown[^1] == "--")
                    {
                        shown.RemoveAt(shown.Count - 1);
                    }
                    notes.Add(context == 0
                        ? $"showing the first {matchesShown} of {matches} matching lines; narrow it with a tighter --grep <regex>"
                        : $"showing {shown.Count} lines: the first {matchesShown} of {matches} matches, each with up to {context} lines of context; narrow it with a tighter --grep <regex> or a smaller -C <n>");
                }
            }
            if (cut is { } longLine)
            {
                notes.Add($"line {longLine} is longer than {byteCap} bytes and is cut at that size, marked {CutMark(byteCap).Trim()}");
            }
            return new JobLog
            {
                Lines = [.. shown], Length = length, Clipped = full || cut is not null, Note = notes.Count == 0 ? null : string.Join("; ", notes),
            };
        }
    }

    private static string CutMark(int byteCap) => $" [cut: longer than {byteCap} bytes]";

    /// <summary><paramref name="text"/> cut, at a whole character, to fit <paramref name="byteCap"/> bytes with its newline and the cut mark.</summary>
    private static string Cut(string text, int byteCap)
    {
        var mark = CutMark(byteCap);
        var budget = byteCap - 1 - Encoding.UTF8.GetByteCount(mark);
        var kept = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > budget)
            {
                break;
            }
            kept.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }
        return kept.Append(mark).ToString();
    }

    /// <summary>How many lines are left in <paramref name="reader"/>, counted without keeping them: a whole-log read past its cap needs only the total.</summary>
    private static int CountRest(StreamReader reader)
    {
        var buffer = new char[16 * 1024];
        var lines = 0;
        var last = '\n';
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            lines += buffer.AsSpan(0, read).Count('\n');
            last = buffer[read - 1];
        }
        // A last line with no newline after it is a line too.
        return lines + (last == '\n' ? 0 : 1);
    }
}
