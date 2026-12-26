using System.Text.Json;

namespace Pilot.Contracts;

/// <summary>
/// A node that this user may command from here: what it is called (its <c>MachinePrefix</c>, <c>SE1</c>), what stands for the pairing with it (<see cref="PairedNode"/>), and the address it last
/// answered at, as a hint. The pairing has the place, and in the file the name, that a token had before there was one.
/// </summary>
public sealed record HeldGrant(string Name, string Address, string Token)
{
    /// <summary>The address, empty when none is known. What is no address is not kept as one, whoever said it (<see cref="NodeClient.IsAddress"/>): the machine is then looked for as one that is nowhere on record.</summary>
    public string Address { get; init => field = AddressOf(value); } = AddressOf(Address);

    private static string AddressOf(string text) => NodeClient.IsAddress(text) ? text : "";

    /// <summary>
    /// Where it was before it proved its key at an address that came from elsewhere, as an announcement does (<see cref="Address"/>); empty when there is none. Anybody can announce an address and pass on what goes there, and stop
    /// doing so. So this one stays on record and is tried as well, until it answers there again, a person pairs with it anew, or another machine that is held here is proved there: an address is one machine's.
    /// </summary>
    public string Before { get; init => field = AddressOf(value); } = "";

    /// <summary>
    /// The host name a paired node said over the encrypted connection, so that asking for it by that name (<c>--node DESKTOP-…</c>) finds the pairing, whatever
    /// is announced under it. Null in a file from before it was kept.
    /// </summary>
    public string? Host { get; init; }
}

/// <summary>
/// What an older pilot held a token for, which no node takes any more: the node by its name, or by its address alone where the file is from before names were kept.
/// </summary>
public sealed record HeldToken(string? Name, string Address);

/// <summary>
/// <c>client-grants.json</c>: an object of <c>name: { "token": ..., "address": ... }</c>. Each call reads the file afresh, and a
/// write goes to a sibling temporary file moved over the old one, so a reader sees the old file or the new, never half.
/// <para>What is no pairing in it is a token that an older pilot kept there, under the node's name or, in the oldest shape, as <c>host:port: token</c>. Nobody is given it (<see cref="Read"/>), and it stays where it
/// is until this machine's node takes it out and says so (<see cref="DropTokens"/>).</para>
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
    /// A client of the node at <paramref name="endpoint"/> with what this file holds for it, <paramref name="pairing"/> under <paramref name="name"/>: encrypted when the two were paired,
    /// with the key that goes with this file.
    /// </summary>
    public NodeClient Connect(string endpoint, string? pairing, string? name) =>
        NodeClient.Remote(endpoint, pairing, name, PairedNode.Is(pairing) ? DeviceKeys.Beside(Path) : null);

    /// <summary>Every node this user is paired with, as the file has them.</summary>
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

    /// <summary>Changes the entries under one lock: <paramref name="change"/> gets the list and edits it, and says whether it did; the file is written when it did.</summary>
    public void Update(Func<List<HeldGrant>, bool> change)
    {
        lock (Gate)
        {
            var (entries, tokens) = ReadUnlocked();
            if (change(entries))
            {
                WriteUnlocked(entries, tokens);
            }
        }
    }

    /// <summary>Takes out the tokens that an older pilot left in the file, and says what they were held for. None when there are none, or while the file cannot be read.</summary>
    public IReadOnlyList<HeldToken> DropTokens()
    {
        lock (Gate)
        {
            var (entries, tokens) = ReadUnlocked();
            if (tokens.Count > 0)
            {
                WriteUnlocked(entries, []);
            }
            return [.. tokens.Select(t => t.Held)];
        }
    }

    private (List<HeldGrant> Entries, List<(HeldToken Held, string Token)> Tokens) ReadUnlocked()
    {
        var (entries, tokens) = (new List<HeldGrant>(), new List<(HeldToken Held, string Token)>());
        try
        {
            if (!File.Exists(Path))
            {
                return (entries, tokens);
            }
            using var doc = JsonDocument.Parse(ReadBytes());
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (entries, tokens);
            }
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } old)
                {
                    tokens.Add((new HeldToken(null, property.Name.ToLowerInvariant()), old));
                }
                else if (property.Value.ValueKind == JsonValueKind.Object
                    && property.Value.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 } text)
                {
                    var address = (property.Value.TryGetProperty("address", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "").ToLowerInvariant();
                    if (PairedNode.Is(text))
                    {
                        var host = property.Value.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                        var before = property.Value.TryGetProperty("before", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : "";
                        entries.Add(new HeldGrant(property.Name, address, text) { Host = host, Before = before.ToLowerInvariant() });
                    }
                    else
                    {
                        tokens.Add((new HeldToken(property.Name, address), text));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A file that cannot be read holds nothing, and the next save writes a good one.
            return ([], []);
        }
        return (entries, tokens);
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

    private void WriteUnlocked(List<HeldGrant> entries, List<(HeldToken Held, string Token)> tokens)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                WriteEntry(writer, entry.Name, entry.Token, entry.Address, entry.Host, entry.Before);
            }
            // What is held now under the name of one of them has its place in the file.
            foreach (var (held, token) in tokens.Where(t => !entries.Any(e => string.Equals(e.Name, t.Held.Name, StringComparison.OrdinalIgnoreCase))))
            {
                if (held.Name is { } name)
                {
                    WriteEntry(writer, name, token, held.Address, host: null);
                }
                else
                {
                    writer.WriteString(held.Address, token);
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

    private static void WriteEntry(Utf8JsonWriter writer, string name, string token, string address, string? host, string before = "")
    {
        writer.WriteStartObject(name);
        writer.WriteString("token", token);
        writer.WriteString("address", address);
        if (before.Length > 0)
        {
            writer.WriteString("before", before);
        }
        if (host is not null)
        {
            writer.WriteString("host", host);
        }
        writer.WriteEndObject();
    }
}
