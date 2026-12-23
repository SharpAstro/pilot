using System.Net;
using System.Text.Json;

namespace Pilot.Contracts;

/// <summary>
/// One grant this user holds: the node's machine name (its <c>MachinePrefix</c>, <c>SE1</c>), the token (or, for a node this machine was
/// paired with, what <see cref="PairedNode"/> puts in its place), and the address the node last answered at, as a hint. An entry read from the old flat file has no name yet: <see cref="Name"/> is null and
/// <see cref="Address"/> is the key it was saved under, until the address answers and the entry is re-keyed by name.
/// </summary>
public sealed record HeldGrant(string? Name, string Address, string Token)
{
    /// <summary>
    /// The host name a paired node said over the encrypted connection, so that asking for it by that name (<c>--node DESKTOP-…</c>) finds the pairing, whatever
    /// is announced under it. Null for a token's node, and in a file from before it was kept.
    /// </summary>
    public string? Host { get; init; }

    /// <summary>The name, else the address: how the entry is shown and forgotten.</summary>
    public string Key => Name ?? Address;

    /// <summary>Whether the machines were paired: everything between them is encrypted, and no token is held or sent.</summary>
    public bool Paired => PairedNode.Is(Token);

    /// <summary>
    /// Whether what goes to the node is encrypted, as a person is told it: yes when the machines were paired, no with a token, and null for a token's node at this machine's
    /// loopback, which is one reached over SSH (<see cref="SshNode"/>): SSH encrypts that, and the pairing has no part in it.
    /// </summary>
    public bool? Encrypted => Paired ? true
        : Address.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase) || (IPEndPoint.TryParse(Address, out var at) && IPAddress.IsLoopback(at.Address)) ? null
        : false;
}

/// <summary>
/// <c>client-grants.json</c>: an object of <c>name: { "token": ..., "address": ... }</c>. The old shape, <c>host:port: token</c>, is
/// read as it stands (an entry with no name) and written back as it was until it is re-keyed. Each call reads the file afresh, and a
/// write goes to a sibling temporary file moved over the old one, so a reader sees the old file or the new, never half.
/// </summary>
public sealed class HeldGrantFile(string path, Action<TimeSpan>? wait = null)
{
    private static readonly object Gate = new();

    /// <summary>How long in all a file that cannot be read is tried again before it counts as holding nothing.</summary>
    public static readonly TimeSpan ReadPatience = TimeSpan.FromMilliseconds(500);

    // A test's seam: what waits between two tries.
    private readonly Action<TimeSpan> _wait = wait ?? Thread.Sleep;

    /// <summary>The file of this user, for every program but a node with a data folder of its own: <c>&lt;data&gt;/client-grants.json</c>, or the one <c>PILOT_CLIENT_GRANTS</c> names (a test's own).</summary>
    public static string OfUser => Environment.GetEnvironmentVariable("PILOT_CLIENT_GRANTS") is { Length: > 0 } file
        ? file
        : System.IO.Path.Combine(NodeSocket.DefaultDataFolder, "client-grants.json");

    public string Path { get; } = path;

    /// <summary>
    /// A client of the node at <paramref name="endpoint"/> with what this file holds for it, <paramref name="token"/> under <paramref name="name"/>: encrypted when the two were paired,
    /// with the key that goes with this file.
    /// </summary>
    public NodeClient Connect(string endpoint, string? token, string? name) =>
        NodeClient.Remote(endpoint, token, name, PairedNode.Is(token) ? DeviceKeys.Beside(Path) : null);

    /// <summary>Every entry: named ones first by name, then the old address-keyed ones by address.</summary>
    public IReadOnlyList<HeldGrant> Read()
    {
        lock (Gate)
        {
            return ReadUnlocked();
        }
    }

    /// <summary>Changes the entries under one lock: <paramref name="change"/> gets the list and edits it, and says whether it did; the file is written when it did.</summary>
    public void Update(Func<List<HeldGrant>, bool> change)
    {
        lock (Gate)
        {
            var entries = ReadUnlocked();
            if (change(entries))
            {
                WriteUnlocked(entries);
            }
        }
    }

    private List<HeldGrant> ReadUnlocked()
    {
        var entries = new List<HeldGrant>();
        try
        {
            if (!File.Exists(Path))
            {
                return entries;
            }
            using var doc = JsonDocument.Parse(ReadBytes());
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return entries;
            }
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } old)
                {
                    entries.Add(new HeldGrant(null, property.Name.ToLowerInvariant(), old));
                }
                else if (property.Value.ValueKind == JsonValueKind.Object
                    && property.Value.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 } text)
                {
                    var address = property.Value.TryGetProperty("address", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
                    var host = property.Value.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                    entries.Add(new HeldGrant(property.Name, address.ToLowerInvariant(), text) { Host = host });
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A file that cannot be read holds nothing: a token that cannot be read grants nothing, and the next save writes a good one.
            return [];
        }
        return entries;
    }

    // A read can fail for a moment while another program replaces the file, and for a paired node an empty list means a plain connection: tried again first.
    private byte[] ReadBytes()
    {
        var waited = TimeSpan.Zero;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllBytes(Path);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException and not (FileNotFoundException or DirectoryNotFoundException)
                && waited < ReadPatience)
            {
                // 10, 20, 40, 80, 160, then 200 ms, as AtomicFile.Replace waits out a held target.
                var next = TimeSpan.FromMilliseconds(Math.Min(200, 10 << Math.Min(attempt, 5)));
                _wait(next);
                waited += next;
            }
        }
    }

    private void WriteUnlocked(List<HeldGrant> entries)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var entry in entries.OrderBy(e => e.Name is null).ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (entry.Name is null)
                {
                    writer.WriteString(entry.Address, entry.Token);
                }
                else
                {
                    writer.WriteStartObject(entry.Name);
                    writer.WriteString("token", entry.Token);
                    writer.WriteString("address", entry.Address);
                    if (entry.Host is { } host)
                    {
                        writer.WriteString("host", host);
                    }
                    writer.WriteEndObject();
                }
            }
            writer.WriteEndObject();
        }
        if (System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path)) is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
        }
        var temp = Path + "." + Environment.ProcessId + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using (var file = new FileStream(temp, options))
        {
            file.Write(stream.ToArray());
        }
        // Under Gate on purpose: the grants are a few bytes and a hold is a moment, so waiting out a refused rename (up to AtomicFile.Deadline) keeps a
        // second writer from reading the old file and saving over this change. A log is different (RollingLog): it takes a lock for every line.
        AtomicFile.Replace(temp, Path);
    }
}
