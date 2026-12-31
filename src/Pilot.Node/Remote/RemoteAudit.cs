using System.Globalization;
using System.Text;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>A line of the audit log could not be written, so what it is about is not done.</summary>
public sealed class RemoteAuditException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// The audit log of the remote connections (#774): every connection, every request with what came of it, every refusal, and every change of who may connect. It is kept in <c>audit/remote-2026-12.jsonl</c>
/// under the data folder, a file for each month.
/// <para><b>Nothing is done without its line.</b> A line is on the disk before the request is carried out, and one that cannot be written throws: the request is then refused, and
/// <see cref="RemoteAccess"/> ends the connections until the log can be written again.</para>
/// <para><b>Nothing is taken out again.</b> The lines are numbered, one after the other over all the files, so a line that somebody took out leaves a gap that shows. pilot removes none of these files.</para>
/// </summary>
public sealed class RemoteAudit(string dataFolder, TimeProvider time)
{
    private const string Prefix = "remote-";
    private const string Ending = ".jsonl";
    private const int Block = 64 * 1024;

    private readonly Lock _gate = new();
    private long _last = -1;
    private long _entries;

    // The connections that have no end in it, by the number of the line that they began with.
    private readonly SortedDictionary<long, RemoteAuditEntry> _withoutEnd = [];

    /// <summary>The folder its files are in.</summary>
    public string Folder { get; } = Path.Combine(dataFolder, "audit");

    /// <summary>Why the last line could not be written; null when it was.</summary>
    public string? Problem { get; private set; }

    /// <summary>How many entries it has; a command and what came of it are one.</summary>
    /// <exception cref="RemoteAuditException">It cannot be read.</exception>
    public long Count
    {
        get
        {
            lock (_gate)
            {
                return Guarded("read", () =>
                {
                    Load();
                    return _entries;
                });
            }
        }
    }

    /// <summary>The connections that have no end in it, the one that began first in front: those that are open, and those whose end nobody could write.</summary>
    /// <exception cref="RemoteAuditException">It cannot be read.</exception>
    public RemoteAuditEntry[] WithoutEnd
    {
        get
        {
            lock (_gate)
            {
                return Guarded("read", () =>
                {
                    Load();
                    return _withoutEnd.Values.ToArray();
                });
            }
        }
    }

    /// <summary>Writes a line and returns its number.</summary>
    /// <param name="entry">What it says; its number and its time are given here.</param>
    /// <exception cref="RemoteAuditException">It could not be written.</exception>
    public long Write(RemoteAuditEntry entry)
    {
        lock (_gate)
        {
            return Guarded("written", () =>
            {
                Load();
                var next = entry with { No = _last + 1, At = time.GetUtcNow() };
                var line = JsonSerializer.SerializeToUtf8Bytes(next, PilotJsonContext.Default.RemoteAuditEntry);
                Directory.CreateDirectory(Folder);
                Append(Path.Combine(Folder, $"{Prefix}{next.At.ToString("yyyy-MM", CultureInfo.InvariantCulture)}{Ending}"), line);
                _last++;
                _entries += next.Kind == RemoteAuditKinds.Result ? 0 : 1;
                if (IsBeginning(next))
                {
                    _withoutEnd.Add(next.No, next);
                }
                else if (next is { Kind: RemoteAuditKinds.Disconnect, Of: { } of })
                {
                    _withoutEnd.Remove(of);
                }
                Problem = null;
                return _last;
            });
        }
    }

    private static bool IsBeginning(RemoteAuditEntry entry) => entry is { Kind: RemoteAuditKinds.Connect, Result: RemoteAuditResults.Allowed };

    /// <summary>
    /// The entries before the number <paramref name="before"/> (all when null), the newest first and <paramref name="most"/> at most. What came of a command is in the command's own entry.
    /// </summary>
    /// <param name="search">Words that an entry has to hold, in what it says, why, or whose it is; null for every one.</param>
    /// <param name="only"><see cref="RemoteAuditResults.Refused"/> for what was refused or failed, <see cref="RemoteAuditKinds.Change"/> for the person's changes; null for all.</param>
    /// <exception cref="RemoteAuditException">It cannot be read.</exception>
    public RemoteAuditPage Read(long? before = null, int most = 100, string? search = null, string? only = null) => Guarded("read", () =>
    {
        var entries = new List<RemoteAuditEntry>();
        var results = new Dictionary<long, RemoteAuditEntry>();
        long? next = null;
        var (wrong, unread, last) = (0L, 0L, (long?)null);
        foreach (var line in Files().Reverse().SelectMany(LinesBackwards))
        {
            if (Parse(line) is not { } entry)
            {
                unread++;
                continue;
            }
            // One that cannot be read leaves a gap in the numbers too, and counts once.
            wrong += Math.Max(unread, last is { } later ? later - entry.No - 1 : 0);
            (unread, last) = (0, entry.No);
            if (entry is { Kind: RemoteAuditKinds.Result, Of: { } of })
            {
                // The newest says how it ended: before it there may be that it was approved.
                results.TryAdd(of, entry);
                continue;
            }
            if (results.Remove(entry.No, out var result))
            {
                entry = entry with { Result = result.Result, Why = result.Why };
            }
            if (entry.No >= before || !IsWanted(entry, search, only))
            {
                continue;
            }
            if (entries.Count == most)
            {
                next = entries[^1].No;
                break;
            }
            entries.Add(entry);
        }
        // At the end of the log it has to be the first line.
        wrong += next is null ? Math.Max(unread, last is { } first ? first - 1 : 0) : 0;
        return new RemoteAuditPage { Entries = [.. entries], Next = next, Unreadable = (int)Math.Min(wrong, int.MaxValue) };
    });

    private static bool IsWanted(RemoteAuditEntry entry, string? search, string? only) =>
        (only is null || (only == RemoteAuditKinds.Change ? entry.Kind == RemoteAuditKinds.Change : entry.Result is RemoteAuditResults.Refused or RemoteAuditResults.Failed))
        && (search?.Trim() is not { Length: > 0 } words
            || new[] { entry.What, entry.Why, entry.Device, entry.Key, entry.Sent, entry.By, entry.Doer == RemoteAuditDoers.Fleet ? "the fleet" : null }.Any(text => text?.Contains(words, StringComparison.OrdinalIgnoreCase) == true));

    // By name, which is by month.
    private IEnumerable<string> Files() =>
        Directory.Exists(Folder) ? Directory.EnumerateFiles(Folder, $"{Prefix}*{Ending}").Order(StringComparer.Ordinal) : [];

    // Under the gate: where the numbers go on, how many entries there are, and which connections have no end.
    private void Load()
    {
        if (_last >= 0)
        {
            return;
        }
        var (last, entries, ended) = (0L, 0L, new HashSet<long>());
        // One that could not be read to its end begins anew.
        _withoutEnd.Clear();
        foreach (var line in Files().Reverse().SelectMany(LinesBackwards))
        {
            if (Parse(line) is not { } entry)
            {
                continue;
            }
            last = Math.Max(last, entry.No);
            entries += entry.Kind == RemoteAuditKinds.Result ? 0 : 1;
            if (entry is { Kind: RemoteAuditKinds.Disconnect, Of: { } of })
            {
                // Before what it is the end of, but for a clock that was set back to another month in between.
                if (!_withoutEnd.Remove(of))
                {
                    ended.Add(of);
                }
            }
            else if (IsBeginning(entry) && !ended.Remove(entry.No))
            {
                _withoutEnd[entry.No] = entry;
            }
        }
        (_last, _entries) = (last, entries);
    }

    private static RemoteAuditEntry? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, PilotJsonContext.Default.RemoteAuditEntry);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Append(string path, byte[] line)
    {
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var before = file.Length;
        try
        {
            // A line that a crash cut short stays as it is, and the next one is not written onto it.
            if (before > 0)
            {
                file.Seek(-1, SeekOrigin.End);
                if (file.ReadByte() != '\n')
                {
                    file.WriteByte((byte)'\n');
                }
            }
            file.Write([.. line, (byte)'\n']);
            file.Flush(flushToDisk: FileJournal.DiskFlush);
        }
        catch (IOException)
        {
            // A full disk may have taken half of it.
            file.SetLength(before);
            throw;
        }
    }

    // The lines of a file from its end, without holding it all: it is written on while it is read.
    private static IEnumerable<string> LinesBackwards(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var rest = new List<byte[]>();
        var block = new byte[Block];
        for (var end = file.Length; end > 0;)
        {
            var start = Math.Max(0, end - Block);
            file.Seek(start, SeekOrigin.Begin);
            var length = file.ReadAtLeast(block.AsSpan(0, (int)(end - start)), (int)(end - start), throwOnEndOfStream: false);
            end = start;
            while (block.AsSpan(0, length).LastIndexOf((byte)'\n') is >= 0 and var at)
            {
                rest.Insert(0, block[(at + 1)..length]);
                if (Joined(rest) is { Length: > 0 } line)
                {
                    yield return line;
                }
                rest.Clear();
                length = at;
            }
            rest.Insert(0, block[..length]);
        }
        if (Joined(rest) is { Length: > 0 } first)
        {
            yield return first;
        }
    }

    private static string Joined(List<byte[]> parts) => Encoding.UTF8.GetString([.. parts.SelectMany(part => part)]).Trim();

    private T Guarded<T>(string what, Func<T> act)
    {
        try
        {
            return act();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (what == "written")
            {
                Problem = ex.Message;
            }
            throw new RemoteAuditException($"The audit log cannot be {what}: {ex.Message}", ex);
        }
    }
}
