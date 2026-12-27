using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>What is kept of one failing peer over a restart of the node (#2211).</summary>
/// <param name="Name">The peer's name.</param>
/// <param name="FailingSince">When it first failed, with no answer between.</param>
/// <param name="LastAsked">When it was last asked and failed, as of the last write.</param>
/// <param name="Endpoint">The address it was asked at; null when the caller did not say.</param>
/// <param name="Said">Whether the node has said that it is away.</param>
public sealed record KeptPeer(string Name, DateTimeOffset FailingSince, DateTimeOffset LastAsked, string? Endpoint, bool Said);

/// <summary>
/// The failing peers, kept as <c>peer-presence.json</c> in the node's data folder so a restart keeps them (#2211). Written whole and atomically;
/// a missing, broken or unreadable file reads as nobody. It is not part of the store (snapshot and journal).
/// </summary>
public sealed class PeerPresenceFile(string file)
{
    private readonly object _lock = new();

    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "peer-presence.json");

    /// <summary>The peers kept, by name; none when the file is missing or broken. An entry that does not say its name and since when is left out.</summary>
    public KeptPeer[] Read()
    {
        try
        {
            if (!File.Exists(file))
            {
                return [];
            }
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            var peers = new List<KeptPeer>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && Text(item, "name") is { Length: > 0 } name && Time(item, "failingSince") is { } since)
                {
                    peers.Add(new KeptPeer(name, since, Time(item, "lastAsked") ?? since, Text(item, "endpoint"),
                        item.TryGetProperty("said", out var said) && said.ValueKind == JsonValueKind.True));
                }
            }
            return [.. peers.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException or FormatException)
        {
            return [];
        }
    }

    /// <summary>Writes <paramref name="peers"/>; a failed write says so on <see cref="Error"/> and changes nothing else.</summary>
    public void Save(IReadOnlyList<KeptPeer> peers)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
                var temp = file + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    json.WriteStartArray();
                    foreach (var p in peers)
                    {
                        json.WriteStartObject();
                        json.WriteString("name", p.Name);
                        json.WriteString("failingSince", p.FailingSince);
                        json.WriteString("lastAsked", p.LastAsked);
                        json.WriteString("endpoint", p.Endpoint);
                        json.WriteBoolean("said", p.Said);
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                }
                AtomicFile.Replace(temp, file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error.WriteLine($"peer presence: could not write {file}: {ex.Message}");
            }
        }
    }

    private static string? Text(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var time) ? time : null;
}
