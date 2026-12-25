using System.Buffers.Binary;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Pilot.Node.Flights;

/// <summary>How the literal in a script is encoded.</summary>
public enum ScriptBlobEncoding
{
    /// <summary>Base64 of any bytes.</summary>
    Base64,

    /// <summary>What <c>pwsh -EncodedCommand</c> takes: base64 of UTF-16LE.</summary>
    EncodedCommand,
}

/// <summary>One file found in a blob.</summary>
/// <param name="Name">The entry's name as text on one line; <c>outer!inner</c> for one in a nested archive. It is never used as a path.</param>
/// <param name="Size">Its bytes; for a file that was not read it may be only what a header claims.</param>
/// <param name="Text">What it says; null when it was not read.</param>
/// <param name="NotRead">Why it was not read; null when it was.</param>
/// <param name="Outside">Its name leaves the folder it would be unpacked in (<c>..</c>, rooted or a drive letter).</param>
/// <param name="Encoding">How <paramref name="Text"/> was read: <c>utf-8</c>, <c>utf-16le</c> or <c>utf-16be</c>; null with no text.</param>
/// <param name="Packed">Its own bytes are compressed: <paramref name="Text"/> is what comes out of them, not what a run of the file would read.</param>
public sealed record ScriptBlobFile(string Name, long Size, string? Text, string? NotRead, bool Outside = false, string? Encoding = null, bool Packed = false);

/// <summary>What a blob holds, and everything about it that could not be read.</summary>
public sealed record ScriptBlob(IReadOnlyList<ScriptBlobFile> Files, IReadOnlyList<string> Reasons)
{
    /// <summary>What was opened from the blob's own bytes, outermost first, down to the first archive or file: <c>gzip</c>, <c>xz</c>, <c>tar</c>, <c>zip</c>.</summary>
    public IReadOnlyList<string> Layers { get; init; } = [];

    /// <summary>Whether every file the blob holds is listed, read or not; false when damage or a limit may have hidden one.</summary>
    public bool Listed { get; init; } = true;

    /// <summary>Whether everything in the blob was read.</summary>
    public bool Whole => Reasons.Count == 0;
}

/// <summary>
/// Turns the encoded text of a script into the files inside it (#2127): base64, then gzip, zip, tar and tar.xz by their magic bytes, nested.
/// Everything is read in memory under the limits below; nothing is run and nothing is written. What cannot be read is said, never thrown.
/// </summary>
public sealed class ScriptBlobDecoder(IXzReader xz, TimeProvider time)
{
    /// <summary>The most bytes decoded, over all layers together.</summary>
    public const int MaxDecodedBytes = 4 * 1024 * 1024;

    /// <summary>The most files listed.</summary>
    public const int MaxFiles = 200;

    /// <summary>The most layers of compression or archive opened inside one another.</summary>
    public const int MaxLayers = 3;

    /// <summary>The longest one blob is worked on.</summary>
    public static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(10);

    /// <summary>The most characters of text over all files, which is what a review is given.</summary>
    public const int MaxTextCharacters = 150_000;

    private const int MaxName = 300;
    private const int Block = 512;

    public async Task<ScriptBlob> DecodeAsync(string literal, ScriptBlobEncoding encoding, CancellationToken cancellationToken)
    {
        var run = new Run(time, time.GetTimestamp());
        if (run.Base64(literal) is { } bytes)
        {
            if (encoding == ScriptBlobEncoding.EncodedCommand)
            {
                run.Command(bytes);
            }
            else
            {
                await OpenAsync(run, "", bytes, 0, false, true, false, cancellationToken);
            }
        }
        return new ScriptBlob(run.Files, run.Reasons) { Layers = run.Layers, Listed = run.Listed };
    }

    // One run of bytes: a layer to open when its magic says so, else a file's text. <top> is the blob's own bytes, not an entry's;
    // <packed> an entry's bytes that were compressed.
    private async Task OpenAsync(Run run, string name, byte[] data, int layers, bool outside, bool top, bool packed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var kind = KindOf(data);
        if (kind is null)
        {
            // What was read before a limit is still listed.
            run.Leaf(name, data, outside, packed);
            return;
        }
        if (run.Stopped || run.Expired())
        {
            return;
        }
        if (top)
        {
            run.Layers.Add(kind);
        }
        var label = name.Length == 0 ? "the blob" : Shown(name);
        if (layers >= MaxLayers)
        {
            run.Unread(name, data.Length, $"nested more than {MaxLayers} deep", outside);
            return;
        }
        try
        {
            switch (kind)
            {
                case "gzip":
                    if (run.Gunzip(data, label) is { } inflated)
                    {
                        await OpenAsync(run, name, inflated, layers + 1, outside, top, !top, cancellationToken);
                    }
                    break;
                case "xz":
                    var left = MaxTime - time.GetElapsedTime(run.Started);
                    var read = await xz.ReadAsync(data, run.Left, left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken);
                    if (read.Data is not { } tar)
                    {
                        run.Problem($"{label}: {read.Problem ?? "the xz could not be read"}");
                    }
                    else if (!run.Charge(tar.Length))
                    {
                        break;
                    }
                    else if (KindOf(tar) != "tar")
                    {
                        run.Problem($"{label}: the xz holds no tar, so it was not read");
                    }
                    else
                    {
                        // The tar is what the xz layer holds, one layer deeper.
                        await OpenAsync(run, name, tar, layers + 1, outside, top, !top, cancellationToken);
                    }
                    break;
                default:
                    var entries = kind == "zip" ? run.Zip(data, label) : run.Tar(data, label);
                    await EntriesAsync(run, name, entries, layers + 1, outside, cancellationToken);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The bytes are a stranger's: whatever a reader makes of them is said, not thrown.
            run.Problem($"{label}: the {kind} is damaged: {Shown(ex.Message)}");
        }
    }

    private async Task EntriesAsync(Run run, string parent, List<Entry> entries, int layers, bool outside, CancellationToken cancellationToken)
    {
        // A name that comes twice, without regard to case, leaves open which one a script would run.
        var twice = entries.Where(e => !e.Folder).GroupBy(e => KeyOf(e.Name), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        twice.UnionWith(entries.Where(e => e.Folder).Select(e => KeyOf(e.Name)).Intersect(entries.Where(e => !e.Folder).Select(e => KeyOf(e.Name)), StringComparer.OrdinalIgnoreCase));
        foreach (var entry in entries)
        {
            if (entry.Folder)
            {
                continue;
            }
            var name = parent.Length == 0 ? entry.Name : $"{parent}!{entry.Name}";
            var leaves = outside || Leaves(entry.Name);
            if (twice.Contains(KeyOf(entry.Name)))
            {
                run.Unread(name, entry.Size, "its name appears twice, so which one would run is not known", leaves);
            }
            else if (entry.Data is { } data)
            {
                await OpenAsync(run, name, data, layers, leaves, false, false, cancellationToken);
            }
            else
            {
                run.Unread(name, entry.Size, entry.NotRead ?? "not read", leaves);
            }
        }
    }

    private static string? KindOf(ReadOnlySpan<byte> data) =>
        data.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x8B]) ? "gzip"
        : data.StartsWith("PK\u0003\u0004"u8) || data.StartsWith("PK\u0005\u0006"u8) ? "zip"
        : data.StartsWith((ReadOnlySpan<byte>)[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]) ? "xz"
        : data.Length >= Block && data[257..].StartsWith("ustar"u8) ? "tar"
        : null;

    // The name two entries are compared by: the file they would unpack to.
    private static string KeyOf(string name)
    {
        var parts = new List<string>();
        foreach (var part in name.Split('/', '\\'))
        {
            if (part == ".." && parts.Count > 0 && parts[^1] != "..")
            {
                parts.RemoveAt(parts.Count - 1);
            }
            else if (part is not ("" or "."))
            {
                parts.Add(part);
            }
        }
        return string.Join('/', parts);
    }

    private static bool Leaves(string name) =>
        name.StartsWith('/') || name.StartsWith('\\') || (name.Length >= 2 && char.IsAsciiLetter(name[0]) && name[1] == ':') || name.Split('/', '\\').Contains("..");

    /// <summary>A stranger's text on one line: control, format and line-breaking characters escaped, a very long one cut.</summary>
    private static string Shown(string text)
    {
        var shown = new StringBuilder();
        foreach (var c in text)
        {
            if (shown.Length >= MaxName)
            {
                shown.Append(CultureInfo.InvariantCulture, $"‹cut, {text.Length:N0} characters›");
                break;
            }
            _ = c switch
            {
                '\n' => shown.Append("\\n"),
                '\r' => shown.Append("\\r"),
                '\t' => shown.Append("\\t"),
                _ when char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator =>
                    shown.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}"),
                _ => shown.Append(c),
            };
        }
        return shown.ToString();
    }

    // One entry of a zip or tar before it is opened: its data, or why it has none.
    private sealed record Entry(string Name, long Size, byte[]? Data, string? NotRead, bool Folder = false);

    // What one decode has used up and found.
    private sealed class Run(TimeProvider time, long started)
    {
        private int _decoded;
        private int _characters;

        public long Started => started;

        public List<ScriptBlobFile> Files { get; } = [];

        public List<string> Reasons { get; } = [];

        /// <summary>A limit over the whole blob was passed: nothing more is read.</summary>
        public bool Stopped { get; private set; }

        public int Left => MaxDecodedBytes - _decoded;

        public List<string> Layers { get; } = [];

        /// <summary>False once something was met that may hide a file from the list.</summary>
        public bool Listed { get; private set; } = true;

        public void Problem(string reason)
        {
            Reasons.Add(reason);
            Listed = false;
        }

        private void Stop(string reason)
        {
            if (!Stopped)
            {
                Stopped = true;
                Problem(reason);
            }
        }

        public bool Expired()
        {
            if (time.GetElapsedTime(started) < MaxTime)
            {
                return false;
            }
            Stop($"reading it took more than {MaxTime.TotalSeconds:0} s; the rest was not read");
            return true;
        }

        private void TooBig() => Stop(string.Create(CultureInfo.InvariantCulture, $"more than {MaxDecodedBytes:N0} bytes come out of it; the rest was not read"));

        public bool Charge(long bytes)
        {
            if (bytes > Left)
            {
                TooBig();
                return false;
            }
            _decoded += (int)bytes;
            return true;
        }

        public byte[]? Base64(string literal)
        {
            // Four characters make three bytes at most, so a longer literal is refused before it is decoded.
            if (literal.Count(c => !char.IsWhiteSpace(c)) / 4L * 3 > MaxDecodedBytes + 2L)
            {
                TooBig();
                return null;
            }
            var buffer = new byte[(literal.Length / 4 * 3) + 3];
            if (!Convert.TryFromBase64String(literal, buffer, out var written) || written == 0)
            {
                Problem("the base64 is damaged or empty");
                return null;
            }
            return Charge(written) ? buffer[..written] : null;
        }

        public void Command(byte[] bytes)
        {
            var text = bytes.Length % 2 == 0 ? Decode(new UnicodeEncoding(false, false, true), bytes) : null;
            Add("command", bytes.Length, text?.TrimStart('\uFEFF'), "not UTF-16LE text", false, "utf-16le");
        }

        public void Leaf(string name, byte[] data, bool outside, bool packed)
        {
            var span = data.AsSpan();
            var (encoding, text) = span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) ? ("utf-16le", Decode(new UnicodeEncoding(false, false, true), span[2..]))
                : span.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) ? ("utf-16be", Decode(new UnicodeEncoding(true, false, true), span[2..]))
                : ("utf-8", Decode(new UTF8Encoding(false, true), span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? span[3..] : span));
            Add(name.Length == 0 ? "decoded" : name, data.Length, text, "not text", outside, encoding, packed);
        }

        public void Unread(string name, long size, string why, bool outside) => Add(name.Length == 0 ? "decoded" : name, size, null, why, outside, null);

        private static string? Decode(Encoding encoding, ReadOnlySpan<byte> bytes)
        {
            try
            {
                var text = encoding.GetString(bytes);
                return text.Contains('\0') ? null : text;
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        private void Add(string name, long size, string? text, string why, bool outside, string? encoding, bool packed = false)
        {
            if (Files.Count >= MaxFiles)
            {
                Stop($"it holds more than {MaxFiles} files; the rest were not read");
                return;
            }
            if (text is not null && text.Length > MaxTextCharacters - _characters)
            {
                why = string.Create(CultureInfo.InvariantCulture, $"past the {MaxTextCharacters:N0} characters of text that are read");
                text = null;
            }
            var shown = Shown(name);
            _characters += text?.Length ?? 0;
            Files.Add(new ScriptBlobFile(shown, size, text, text is null ? why : null, outside, text is null ? null : encoding, packed));
            if (text is null)
            {
                // The file is on the list: only its text is missing.
                Reasons.Add($"{shown}: {why}");
            }
        }

        // Reads to the end, counting the bytes that really come out; null once a limit is passed.
        private byte[]? Drain(Stream stream, bool charge)
        {
            using var all = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (!Expired())
            {
                var n = stream.Read(buffer);
                if (n == 0)
                {
                    return all.ToArray();
                }
                if (charge ? !Charge(n) : all.Length + n > MaxDecodedBytes)
                {
                    TooBig();
                    break;
                }
                all.Write(buffer, 0, n);
            }
            return null;
        }

        public byte[]? Gunzip(byte[] data, string label)
        {
            using var gzip = new GZipStream(new MemoryStream(data, writable: false), CompressionMode.Decompress);
            if (Drain(gzip, charge: true) is not { } inflated)
            {
                return null;
            }
            // GZipStream gives what it could of a cut stream without a word, so the trailer's size and checksum are held to what came out.
            var size = data.Length >= 18 ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(data.Length - 4)) : uint.MaxValue;
            if (size > inflated.Length || Crc32(inflated.AsSpan(inflated.Length - (int)size)) != BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(data.Length - 8)))
            {
                Problem($"{label}: the gzip is damaged, cut short or has bytes after its end");
            }
            return inflated;
        }

        public List<Entry> Zip(byte[] data, string label)
        {
            using var zip = new ZipArchive(new MemoryStream(data, writable: false), ZipArchiveMode.Read);
            var entries = new List<Entry>();
            foreach (var e in zip.Entries)
            {
                if (Full(entries) || Stopped || Expired())
                {
                    break;
                }
                // The high half of the attributes is a Unix mode, when the zip was made on one.
                var type = (e.ExternalAttributes >> 16) & 0xF000;
                var folder = e.FullName.EndsWith('/') || e.FullName.EndsWith('\\');
                if (folder && e.Length == 0)
                {
                    entries.Add(new Entry(e.FullName, 0, null, null, Folder: true));
                }
                else if (folder || type is not (0 or 0x8000))
                {
                    entries.Add(new Entry(e.FullName, e.Length, null, type == 0xA000 ? "a symbolic link" : "not a plain file"));
                }
                else if (e.IsEncrypted)
                {
                    entries.Add(new Entry(e.FullName, e.Length, null, "encrypted"));
                }
                else
                {
                    entries.Add(ZipFileOf(e));
                }
            }
            return entries;
        }

        private Entry ZipFileOf(ZipArchiveEntry e)
        {
            try
            {
                using var stream = e.Open();
                return Drain(stream, charge: true) is not { } bytes ? new Entry(e.FullName, e.Length, null, "past a limit")
                    : Crc32(bytes) != e.Crc32 ? new Entry(e.FullName, bytes.Length, null, "damaged: its checksum does not match")
                    : new Entry(e.FullName, bytes.Length, bytes, null);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                return new Entry(e.FullName, e.Length, null, $"damaged: {Shown(ex.Message)}");
            }
        }

        // Whether one more entry would be past the file limit: it says so once and gathering stops.
        private bool Full(List<Entry> entries)
        {
            if (Files.Count + entries.Count(e => !e.Folder) < MaxFiles)
            {
                return false;
            }
            Problem($"it holds more than {MaxFiles} files; the rest were not read");
            return true;
        }

        public List<Entry> Tar(byte[] data, string label)
        {
            var entries = new List<Entry>();
            using var stream = new MemoryStream(data, writable: false);
            using var reader = new TarReader(stream);
            long end = 0;
            try
            {
                while (!Stopped && !Expired())
                {
                    if (reader.GetNextEntry() is not { } entry)
                    {
                        // A tar ends in zero blocks. Anything else after the last entry is something that was not looked at.
                        if (data.Length - end < Block || data.AsSpan((int)end).ContainsAnyExcept((byte)0))
                        {
                            Problem($"{label}: the tar is cut short or has bytes after its end, which were not read");
                        }
                        break;
                    }
                    var more = TarEntryOf(entry, entries);
                    end = Math.Min(data.Length, (stream.Position + Block - 1) / Block * Block);
                    if (!more)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The entries read before the damage are still shown.
                Problem(ex is EndOfStreamException
                    ? $"{label}: the tar is cut short, so not all of it was read"
                    : $"{label}: the tar is damaged: {Shown(ex.Message)}");
            }
            return entries;
        }

        // Adds what one tar entry is; false when no more are to be read.
        private bool TarEntryOf(System.Formats.Tar.TarEntry entry, List<Entry> entries)
        {
            if (entry is PaxGlobalExtendedAttributesTarEntry global)
            {
                // git archive writes a comment here; a path or a size set for every entry would change what unpacks.
                if (global.GlobalExtendedAttributes.Keys.Any(k => k is "path" or "linkpath" or "size"))
                {
                    Problem("a tar's global header renames or resizes entries, which is not read");
                }
                return true;
            }
            if (entry.EntryType == TarEntryType.Directory)
            {
                entries.Add(new Entry(entry.Name, 0, null, null, Folder: true));
                return true;
            }
            if (Full(entries))
            {
                return false;
            }
            var why = entry.EntryType switch
            {
                TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile => null,
                TarEntryType.SymbolicLink => "a symbolic link",
                TarEntryType.HardLink => "a hard link",
                TarEntryType.BlockDevice or TarEntryType.CharacterDevice or TarEntryType.Fifo => "a device",
                _ => $"a tar entry of a kind that is not read ({entry.EntryType})",
            };
            if (why is not null)
            {
                entries.Add(new Entry(entry.Name, entry.Length, null, why));
                return true;
            }
            var bytes = entry.DataStream is { } content ? Drain(content, charge: false) : [];
            if (bytes is null)
            {
                return false;
            }
            entries.Add(bytes.Length == entry.Length
                ? new Entry(entry.Name, bytes.Length, bytes, null)
                : new Entry(entry.Name, entry.Length, null, "damaged: it is cut short"));
            return true;
        }
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(n => Enumerable.Range(0, 8).Aggregate((uint)n, (c, _) => (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1))];
}
