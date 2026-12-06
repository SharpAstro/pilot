using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The end of a job's log, for the Background tasks page: read from its last <see cref="JobLog.ByteLimit"/> bytes, so a
/// suite's megabytes are never read whole, while the job may still be writing it.
/// </summary>
public static class JobLogs
{
    /// <summary>
    /// How a session reads job <paramref name="jobId"/>'s output: the <c>pilot job</c> command, which its allow rule covers, never the log's path,
    /// which lies outside its plane and stops it on a permission prompt (#1730). One wording for every message, so they cannot drift.
    /// </summary>
    public static string ReadWith(string jobId) => $"`pilot job {jobId} log` prints the whole output, and `pilot job {jobId} log --grep <pattern>` only the lines matching it (add `-C <n>` for context)";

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
    /// <paramref name="lineCap"/> lines and <paramref name="byteCap"/> bytes of text; when it clips, <see cref="JobLog.Note"/> says how to narrow.
    /// Null when there is no such file. A pure function over the file: the job's writer may still hold it.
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
            string text;
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                text = reader.ReadToEnd();
            }
            var lines = text.ReplaceLineEndings("\n").Split('\n').ToList();
            if (lines.Count > 0 && lines[^1].Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }
            var shown = new List<string>();
            var total = lines.Count;
            if (grep is null)
            {
                shown.AddRange(lines);
            }
            else
            {
                context = Math.Max(0, context);
                var hit = new bool[lines.Count];
                total = 0;
                for (var i = 0; i < lines.Count; i++)
                {
                    hit[i] = grep.IsMatch(lines[i]);
                    total += hit[i] ? 1 : 0;
                }
                var last = -1;
                for (var i = 0; i < lines.Count; i++)
                {
                    if (!hit[i])
                    {
                        continue;
                    }
                    var from = Math.Max(last + 1, i - context);
                    var to = Math.Min(lines.Count - 1, i + context);
                    if (context > 0 && last >= 0 && from > last + 1)
                    {
                        shown.Add("--");
                    }
                    for (var j = from; j <= to; j++)
                    {
                        shown.Add($"{j + 1}{(hit[j] ? ':' : '-')} {lines[j]}");
                    }
                    last = Math.Max(last, to);
                }
            }
            var keep = 0;
            var bytes = 0;
            while (keep < shown.Count && keep < lineCap && (bytes += Encoding.UTF8.GetByteCount(shown[keep]) + 1) <= byteCap)
            {
                keep++;
            }
            var clipped = keep < shown.Count;
            if (clipped)
            {
                shown.RemoveRange(keep, shown.Count - keep);
            }
            var note = clipped
                ? $"clipped to the first {keep} lines of {(grep is null ? "the log" : $"{total} matches")}; narrow it with --grep <regex> and -C <n>"
                : null;
            return new JobLog { Lines = [.. shown], Length = length, Clipped = clipped, Note = note };
        }
    }
}
