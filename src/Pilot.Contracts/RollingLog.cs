using System.Globalization;
using System.Text;

namespace Pilot.Contracts;

/// <summary>
/// A small rolling log file under the pilot2 data folder: <c>logs/&lt;name&gt;.log</c>, a timestamp on each line, rolled to
/// <c>&lt;name&gt;.1.log</c> once it passes <see cref="DefaultMaxBytes"/> (one old file is kept, the one before it goes).
/// Thread-safe, and it never throws into its caller: a log that cannot be written is a log that is not there, never a
/// window that falls over.
/// </summary>
public sealed class RollingLog
{
    /// <summary>The size at which a log rolls.</summary>
    public const long DefaultMaxBytes = 4 * 1024 * 1024;

    /// <summary>Points the logs folder elsewhere (a test's temp folder); null is the default, <c>logs</c> under the data folder.</summary>
    public static string? FolderOverride { get; set; }

    /// <summary>Points the logs folder elsewhere for a child process (a test running pilot-gui as one): <see cref="FolderOverride"/>, from the environment.</summary>
    public const string FolderEnvironmentVariable = "PILOT_LOG_FOLDER";

    /// <summary>The folder the logs live in.</summary>
    public static string Folder => FolderOverride
        ?? (Environment.GetEnvironmentVariable(FolderEnvironmentVariable) is { Length: > 0 } fromEnv ? fromEnv : null)
        ?? System.IO.Path.Combine(NodeSocket.DefaultDataFolder, "logs");

    private readonly object _gate = new();
    private readonly long _maxBytes;
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>The log's current file.</summary>
    public string Path { get; }

    /// <summary>The file it rolls to.</summary>
    public string RolledPath { get; }

    /// <param name="name">The log's name: <c>gui</c> is <c>logs/gui.log</c>.</param>
    /// <param name="maxBytes">The size at which it rolls.</param>
    /// <param name="folder">A folder other than <see cref="Folder"/>.</param>
    /// <param name="clock">What stamps a line (a test's own).</param>
    public RollingLog(string name, long maxBytes = DefaultMaxBytes, string? folder = null, Func<DateTimeOffset>? clock = null)
    {
        var dir = folder ?? Folder;
        Path = System.IO.Path.Combine(dir, name + ".log");
        RolledPath = System.IO.Path.Combine(dir, name + ".1.log");
        _maxBytes = maxBytes;
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    /// <summary>
    /// The log's last <paramref name="tail"/> lines, the rest taken from the rolled file when the current one is short of them; null when there is no current file.
    /// Read alongside a writer that still has the files open, as the log is being appended to.
    /// </summary>
    public async Task<List<string>?> ReadTailAsync(int tail, CancellationToken cancellationToken)
    {
        if (await ReadLinesAsync(Path, cancellationToken).ConfigureAwait(false) is not { } lines)
        {
            return null;
        }
        if (lines.Count < tail && await ReadLinesAsync(RolledPath, cancellationToken).ConfigureAwait(false) is { } rolled)
        {
            lines.InsertRange(0, rolled.Skip(Math.Max(0, rolled.Count - (tail - lines.Count))));
        }
        lines.RemoveRange(0, Math.Max(0, lines.Count - tail));
        return lines;
    }

    // A file's lines, or null when there is none (it may roll away between a look and the open).
    private static async Task<List<string>?> ReadLinesAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                lines.Add(line);
            }
            return lines;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Appends <paramref name="text"/>, one stamped line for each of its lines.</summary>
    /// <returns>False when the log could not be written (a caller with a catastrophic error says it elsewhere); true when it was, or there was nothing to write.</returns>
    public bool Write(string text)
    {
        try
        {
            var stamp = _clock().ToString("yyyy-MM-dd HH:mm:ss.fff ", CultureInfo.InvariantCulture);
            var sb = new StringBuilder();
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.TrimEnd('\r');
                if (trimmed.Length > 0)
                {
                    sb.Append(stamp).Append(trimmed).Append('\n');
                }
            }
            if (sb.Length == 0)
            {
                return true;
            }

            lock (_gate)
            {
                Directory.CreateDirectory(PathFolder.Of(Path));
                if (new FileInfo(Path) is { Exists: true } info && info.Length >= _maxBytes)
                {
                    File.Move(Path, RolledPath, overwrite: true);
                }
                File.AppendAllText(Path, sb.ToString());
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
