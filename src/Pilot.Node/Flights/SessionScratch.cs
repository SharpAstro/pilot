using System.Buffers;
using System.Text.Json;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// A scratch folder under <c>&lt;temp&gt;/claude</c> and the sessions it belongs to; no owner means nobody can tell.
/// <paramref name="OwnersUnread"/> says a transcript, or a folder of them, could not be read, so there may be an owner that is not
/// listed: only ever for an <c>s/&lt;digits&gt;</c> folder, as the other layout names its owner itself.
/// </summary>
public sealed record SessionScratchFolder(string Path, IReadOnlyList<string> Owners, bool OwnersUnread = false);

/// <summary>
/// Finds the scratch Claude Code keeps per session under <c>&lt;temp&gt;/claude</c> and tells whose it is (#2146). Two layouts:
/// <c>&lt;project&gt;/&lt;session id&gt;</c>, owned by the session the folder names, and <c>s/&lt;digits&gt;</c>, whose owner is only
/// written in that session's own transcript, in the <c>environment</c> attachment that gave it the scratchpad. Every other entry
/// there is not listed, and no link or junction is entered. It only reads: what is deleted is <see cref="DiskSweep"/>'s call.
/// What a transcript said is kept, so one instance reads each transcript once.
/// </summary>
public sealed class SessionScratch
{
    /// <summary>How far into a transcript its owner line is looked for.</summary>
    public const int ReadBound = 4 * 1024 * 1024;

    // What was found in a transcript: the s/<digits> it was given, else how long it was, so it is read again only once it has grown.
    private readonly record struct Read(string? Digits, long Length);

    private readonly Dictionary<string, Read> _transcripts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the last <see cref="Find"/> could not read <c>&lt;temp&gt;/claude</c>, or a folder in it; false when it is not there.</summary>
    public bool Unread { get; private set; }

    // Whether the owners of this Find are short of a transcript, or a folder of them, that could not be read.
    private bool _ownersUnread;

    /// <summary>The scratch folders of both layouts with their owners. Names only: nothing is sized, and no transcript is read unless there is an <c>s</c> folder.</summary>
    public IReadOnlyList<SessionScratchFolder> Find(string tempFolder, ClaudeProfile profile, CancellationToken cancellationToken = default)
    {
        var found = new List<SessionScratchFolder>();
        var numbered = new List<(string Path, string Digits)>();
        var root = Path.Combine(tempFolder, "claude");
        Unread = false;
        if (!IsFolder(root))
        {
            // Something is there that is not a folder to look in (a file, a link, no access).
            Unread = Path.Exists(root);
            return found;
        }
        foreach (var project in Folders(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isNumbered = Path.GetFileName(project).Equals("s", StringComparison.OrdinalIgnoreCase);
            foreach (var folder in Folders(project))
            {
                var name = Path.GetFileName(folder);
                if (isNumbered)
                {
                    if (IsDigits(name))
                    {
                        numbered.Add((folder, name));
                    }
                }
                else if (Guid.TryParseExact(name, "D", out _))
                {
                    found.Add(new SessionScratchFolder(folder, [name]));
                }
            }
        }
        if (numbered.Count > 0)
        {
            var owners = Owners(profile, cancellationToken);
            found.AddRange(numbered.Select(n => new SessionScratchFolder(n.Path, [.. owners[n.Digits]], _ownersUnread)));
        }
        return found;
    }

    // The sessions of each s/<digits>, read from every transcript of the profile.
    private ILookup<string, string> Owners(ClaudeProfile profile, CancellationToken cancellationToken)
    {
        var owners = new List<(string Digits, string Session)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _ownersUnread = false;
        foreach (var project in List(() => Directory.EnumerateDirectories(Path.Combine(profile.Root, "projects"))))
        {
            foreach (var transcript in List(() => Directory.EnumerateFiles(project, "*.jsonl")))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = Path.GetFileNameWithoutExtension(transcript);
                if (!Guid.TryParseExact(id, "D", out _))
                {
                    continue;
                }
                seen.Add(transcript);
                if (DigitsOf(transcript) is { } digits)
                {
                    owners.Add((digits, id));
                }
            }
        }
        foreach (var gone in _transcripts.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _transcripts.Remove(gone);
        }
        return owners.ToLookup(o => o.Digits, o => o.Session, StringComparer.Ordinal);
    }

    private string? DigitsOf(string transcript)
    {
        var known = _transcripts.TryGetValue(transcript, out var last);
        if (known && last.Digits is not null)
        {
            return last.Digits;
        }
        try
        {
            using var stream = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            var length = stream.Length;
            // A transcript only grows at its end: one read to the bound already has nothing new within it.
            if (known && (length <= last.Length || last.Length >= ReadBound))
            {
                return null;
            }
            var digits = FirstGiven(stream);
            _transcripts[transcript] = new Read(digits, length);
            return digits;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // One gone since the listing has nothing to say; any other may name an owner nobody has read.
            _ownersUnread |= ex is not (FileNotFoundException or DirectoryNotFoundException);
            return null;
        }
    }

    // The s/<digits> of the first environment attachment within the bound, read line by line from the head.
    private static string? FirstGiven(Stream stream)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int held = 0, total = 0;
            while (total < ReadBound)
            {
                if (held == buffer.Length)
                {
                    var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, held).CopyTo(bigger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }
                var read = stream.Read(buffer, held, Math.Min(buffer.Length - held, ReadBound - total));
                if (read == 0)
                {
                    // The last line may have no newline yet; a half-written one does not parse.
                    return Given(buffer.AsMemory(0, held));
                }
                total += read;
                var end = held + read;
                var start = 0;
                for (int newline; (newline = Array.IndexOf(buffer, (byte)'\n', start, end - start)) >= 0; start = newline + 1)
                {
                    if (Given(buffer.AsMemory(start, newline - start)) is { } digits)
                    {
                        return digits;
                    }
                }
                held = end - start;
                buffer.AsSpan(start, held).CopyTo(buffer);
            }
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The s/<digits> a line gives its session. Only the attachment itself counts: a path in a message, a tool result or a
    // request blob is a mention of a folder that may be another session's.
    private static string? Given(ReadOnlyMemory<byte> line)
    {
        // Most lines never name one, and parsing is the costly part.
        if (line.Span.IndexOf("scratchpadDirectory"u8) < 0)
        {
            return null;
        }
        if (line.Span.StartsWith("\uFEFF"u8))
        {
            line = line[3..];
        }
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && ClaudeAgentsJson.Text(root, "type") == "attachment"
                && root.TryGetProperty("attachment", out var attachment) && attachment.ValueKind == JsonValueKind.Object
                && ClaudeAgentsJson.Text(attachment, "type") == "environment"
                    ? FindDirectory(attachment)
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // The attachment's scratchpadDirectory, wherever in it the property sits.
    private static string? FindDirectory(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var property in element.EnumerateObject())
        {
            var found = property.NameEquals("scratchpadDirectory") && property.Value.ValueKind == JsonValueKind.String
                ? DigitsIn(property.Value.GetString() ?? "")
                : FindDirectory(property.Value);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    // The digits of a path ending in claude/s/<digits>/scratchpad. Only that end is compared: the user folder before it is
    // sometimes written in its 8.3 short form.
    private static string? DigitsIn(string path) =>
        path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries) is [.., var claude, var s, var digits, var pad]
        && claude.Equals("claude", StringComparison.OrdinalIgnoreCase)
        && s.Equals("s", StringComparison.OrdinalIgnoreCase)
        && pad.Equals("scratchpad", StringComparison.OrdinalIgnoreCase)
        && IsDigits(digits)
            ? digits
            : null;

    private static bool IsDigits(string name) => name.Length > 0 && name.All(char.IsAsciiDigit);

    private static bool IsFolder(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The folders in a folder that are not links.
    private IEnumerable<string> Folders(string folder)
    {
        try
        {
            return [.. new DirectoryInfo(folder).EnumerateDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint)).Select(d => d.FullName)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Unread = true;
            return [];
        }
    }

    private IEnumerable<string> List(Func<IEnumerable<string>> list)
    {
        try
        {
            return [.. list()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder that is not there holds no transcript.
            _ownersUnread |= ex is not DirectoryNotFoundException;
            return [];
        }
    }
}
