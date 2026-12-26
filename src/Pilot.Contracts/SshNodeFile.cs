using System.Text.Json;

namespace Pilot.Contracts;

/// <summary>
/// One node reached over an SSH port forward: <see cref="Name"/> is the node's machine name (the name its pairing is held under),
/// <see cref="Target"/> what <c>ssh</c> is given (<c>user@host</c> or a host alias from the person's own ssh config),
/// <see cref="RemotePort"/> the port the node serves on over there and <see cref="LocalPort"/> the loopback port here that the forward listens on.
/// </summary>
public sealed record SshNode(string Name, string Target, int RemotePort, int LocalPort)
{
    /// <summary>An entry whose node serves on the default LAN port (<see cref="NodeWire.DefaultLanPort"/>).</summary>
    public SshNode(string name, string target, int localPort) : this(name, target, NodeWire.DefaultLanPort, localPort)
    {
    }

    /// <summary>The loopback address the forward listens on, <c>127.0.0.1:&lt;local&gt;</c>.</summary>
    public string Local => $"127.0.0.1:{LocalPort}";

    /// <summary>
    /// How to type a pairing's <paramref name="code"/> on that machine from here, as nobody may be in front of it. A code is the person's to type, and what comes along with ssh is not seen to be theirs over there, so it takes a
    /// login. The two commands are meant to be copied, so they have what the person gave ssh and the code that this machine worked out: nothing that the other machine says belongs in them.
    /// </summary>
    public string TypeCode(string code) => $"log in there (ssh {Target}) and run: pilot connect --code {code.Replace(" ", "", StringComparison.Ordinal)}";
}

/// <summary>
/// <c>ssh-nodes.json</c> in the data folder: an array of <see cref="SshNode"/>. Each call reads the file afresh, and a write goes to a sibling
/// temporary file moved over the old one (<see cref="AtomicFile.Replace"/>), so a reader sees the old file or the new, never half; off Windows the
/// file is the user's alone. A file that cannot be read holds nothing.
/// </summary>
public sealed class SshNodeFile(string path)
{
    private static readonly object Gate = new();

    /// <summary>The environment variable a test sets for a file of its own.</summary>
    public const string EnvironmentVariable = "PILOT_SSH_NODES";

    public string Path { get; } = path;

    /// <summary>The file a node keeps in <paramref name="dataFolder"/>, or the one <see cref="EnvironmentVariable"/> names.</summary>
    public static SshNodeFile In(string dataFolder) =>
        new(Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } own ? own : System.IO.Path.Combine(dataFolder, "ssh-nodes.json"));

    /// <summary>
    /// Why <paramref name="target"/> may not be given to ssh, or null when it may. Refused when empty, when it starts with a dash (ssh would take
    /// it as an option) and when it holds whitespace or a control character.
    /// </summary>
    public static string? RefusalOf(string? target)
    {
        if (string.IsNullOrEmpty(target))
        {
            return "The ssh target is empty: give user@host or a host name from your ssh config";
        }
        if (target[0] == '-')
        {
            return $"The ssh target '{target}' starts with a dash, which ssh would read as an option";
        }
        if (target.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return $"The ssh target '{target}' holds whitespace or a control character";
        }
        return null;
    }

    /// <summary>Every entry, by name; none when the file is missing or unreadable. An entry with a refused target or a bad port is left out.</summary>
    public IReadOnlyList<SshNode> Read()
    {
        lock (Gate)
        {
            return ReadUnlocked();
        }
    }

    /// <summary>The entry whose forward on this machine is <paramref name="endpoint"/> (<see cref="SshNode.Local"/>); null for any other address.</summary>
    public SshNode? AtForward(string endpoint) => Read().FirstOrDefault(e => string.Equals(e.Local, endpoint, StringComparison.OrdinalIgnoreCase));

    /// <summary>Changes the entries under one lock: <paramref name="change"/> gets the list and edits it, and says whether it did; the file is written when it did.</summary>
    public void Update(Func<List<SshNode>, bool> change)
    {
        lock (Gate)
        {
            var entries = ReadUnlocked().ToList();
            if (change(entries))
            {
                WriteUnlocked(entries);
            }
        }
    }

    private List<SshNode> ReadUnlocked()
    {
        var entries = new List<SshNode>();
        try
        {
            if (!File.Exists(Path))
            {
                return entries;
            }
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return entries;
            }
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() is not { Length: > 0 } machine
                    || !item.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.String || RefusalOf(target.GetString()) is not null
                    || PortOf(item, "localPort") is not { } localPort)
                {
                    continue;
                }
                entries.Add(new SshNode(machine, target.GetString() ?? "", PortOf(item, "remotePort") ?? NodeWire.DefaultLanPort, localPort));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A file that cannot be read holds nothing; the next save writes a good one.
            return [];
        }
        return entries;
    }

    // Null for what is no port, be it out of range or no number at all.
    private static int? PortOf(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var port) && port is >= 1 and <= 65535 ? port : null;

    private void WriteUnlocked(List<SshNode> entries)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                writer.WriteStartObject();
                writer.WriteString("name", entry.Name);
                writer.WriteString("target", entry.Target);
                writer.WriteNumber("remotePort", entry.RemotePort);
                writer.WriteNumber("localPort", entry.LocalPort);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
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
        AtomicFile.Replace(temp, Path);
    }
}
