using System.Text.Json;

namespace Pilot.Contracts;

/// <summary>
/// One grant this user holds: the node's machine name (its <c>MachinePrefix</c>, <c>SE1</c>), what stands for the pairing with it (<see cref="PairedNode"/>) or, for one
/// reached over SSH, the token, and the address the node last answered at, as a hint. An entry read from the old flat file has no name yet: <see cref="Name"/> is null and
/// <see cref="Address"/> is the key it was saved under, until the address answers and the entry is re-keyed by name.
/// </summary>
public sealed record HeldGrant(string? Name, string Address, string Token)
{
    /// <summary>The address, empty when none is known. What is no address is not kept as one, whoever said it (<see cref="NodeClient.IsAddress"/>): the machine is then looked for as one that is nowhere on record.</summary>
    public string Address { get; init => field = AddressOf(value); } = AddressOf(Address);

    private static string AddressOf(string text) => NodeClient.IsAddress(text) ? text : "";

    /// <summary>
    /// The host name a paired node said over the encrypted connection, so that asking for it by that name (<c>--node DESKTOP-…</c>) finds the pairing, whatever
    /// is announced under it. Null for a node held by a token, and in a file from before it was kept.
    /// </summary>
    public string? Host { get; init; }

    /// <summary>
    /// A token's entry whose address was blanked because another node is at its SSH forward's port now: it is found by its name, and is still a token for over SSH.
    /// Without this, an entry with no address is not known to be one, so its token is out of use.
    /// </summary>
    public bool Forwarded { get; init; }

    /// <summary>The name, else the address: how the entry is shown and forgotten.</summary>
    public string Key => Name ?? Address;

    /// <summary>
    /// Whether the machines were paired: everything between them is encrypted, and no token is held or sent. The others are held by a token, over SSH, which encrypts what goes
    /// through it by itself.
    /// </summary>
    public bool Paired => PairedNode.Is(Token);

    /// <summary>Whether this may be used at <paramref name="endpoint"/>: a pairing wherever its node is, a token at this machine's loopback only, where an SSH forward starts.</summary>
    public bool GoesTo(string endpoint) => Paired || NodeClient.IsLoopback(endpoint);
}

/// <summary>
/// <c>client-grants.json</c>: an object of <c>name: { "token": ..., "address": ... }</c>. The old shape, <c>host:port: token</c>, is
/// read as it stands (an entry with no name) and written back as it was until it is re-keyed. Each call reads the file afresh, and a
/// write goes to a sibling temporary file moved over the old one, so a reader sees the old file or the new, never half.
/// <para>A token for a node on the network, from before two machines had to be paired, is out of use: it went there in the clear with every command, so it is neither read
/// nor sent again, over SSH neither. It stays in the file until the two are paired, which hands it back to its node: one whose pilot still takes tokens ends it then.</para>
/// </summary>
public sealed class HeldGrantFile(string path, Action<TimeSpan>? wait = null)
{
    private static readonly object Gate = new();

    /// <summary>How long in all a file that cannot be read is tried again before it counts as holding nothing.</summary>
    public static readonly TimeSpan ReadPatience = TimeSpan.FromMilliseconds(500);

    // A test's seam: what waits between two tries.
    private readonly Action<TimeSpan> _wait = wait ?? Thread.Sleep;

    /// <summary>The file of this user, for every program but a node with a data folder of its own: <c>&lt;data&gt;/client-grants.json</c>, or the one <c>PILOT_CLIENT_GRANTS</c> names (a test's own).</summary>
    public static string OfUser => In(NodeSocket.DefaultDataFolder);

    /// <summary>The file of a node with the data folder <paramref name="dataFolder"/>, as <see cref="OfUser"/> is that of the user's own.</summary>
    public static string In(string dataFolder) => Environment.GetEnvironmentVariable("PILOT_CLIENT_GRANTS") is { Length: > 0 } file
        ? file
        : System.IO.Path.Combine(dataFolder, "client-grants.json");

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
            return ReadUnlocked().Entries;
        }
    }

    /// <summary>
    /// Every entry, or null when the file is there and cannot be opened. To <see cref="Read"/> that is a file that holds nothing, which is right for whoever wants to use an entry; whoever adds one that
    /// is missing would write the file anew without all the others.
    /// </summary>
    public IReadOnlyList<HeldGrant>? ReadOrNull()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(Path))
                {
                    ReadBytes();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            return ReadUnlocked().Entries;
        }
    }

    /// <summary>The tokens that are out of use (see the class): never sent, their nodes to be paired with instead.</summary>
    public IReadOnlyList<HeldGrant> ReadOutOfUse()
    {
        lock (Gate)
        {
            return ReadUnlocked().OutOfUse;
        }
    }

    /// <summary>Changes the entries under one lock: <paramref name="change"/> gets the list and edits it, and says whether it did; the file is written when it did.</summary>
    public void Update(Func<List<HeldGrant>, bool> change) => Update((entries, _) => change(entries));

    /// <summary>As the other, for a pairing: <paramref name="change"/> also gets the tokens that are out of use, to take out its node's.</summary>
    public void Update(Func<List<HeldGrant>, List<HeldGrant>, bool> change)
    {
        lock (Gate)
        {
            var (entries, outOfUse) = ReadUnlocked();
            if (change(entries, outOfUse))
            {
                // What is held now under the key of one of them has its place in the file.
                WriteUnlocked([.. entries, .. outOfUse.Where(o => !entries.Any(e => string.Equals(e.Key, o.Key, StringComparison.OrdinalIgnoreCase)))]);
            }
        }
    }

    private (List<HeldGrant> Entries, List<HeldGrant> OutOfUse) ReadUnlocked()
    {
        var (entries, outOfUse) = (new List<HeldGrant>(), new List<HeldGrant>());
        try
        {
            if (!File.Exists(Path))
            {
                return (entries, outOfUse);
            }
            using var doc = JsonDocument.Parse(ReadBytes());
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (entries, outOfUse);
            }
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                HeldGrant? entry = null;
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } old)
                {
                    entry = new HeldGrant(null, property.Name.ToLowerInvariant(), old);
                }
                else if (property.Value.ValueKind == JsonValueKind.Object
                    && property.Value.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 } text)
                {
                    var address = property.Value.TryGetProperty("address", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
                    var host = property.Value.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                    var forwarded = property.Value.TryGetProperty("forwarded", out var f) && f.ValueKind == JsonValueKind.True;
                    entry = new HeldGrant(property.Name, address.ToLowerInvariant(), text) { Host = host, Forwarded = forwarded };
                }
                // An old entry is found by its address alone.
                if (entry is { Key.Length: > 0 })
                {
                    var inUse = entry.Address.Length == 0 ? entry.Paired || entry.Forwarded : entry.GoesTo(entry.Address);
                    (inUse ? entries : outOfUse).Add(entry);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A file that cannot be read holds nothing: a token that cannot be read grants nothing, and the next save writes a good one.
            return ([], []);
        }
        return (entries, outOfUse);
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
                    if (entry.Forwarded && entry.Address.Length == 0)
                    {
                        writer.WriteBoolean("forwarded", true);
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
