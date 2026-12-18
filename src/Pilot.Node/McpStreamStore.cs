using System.Text.Json;

namespace Pilot.Node;

/// <summary>
/// What the node keeps per MCP session name across its restarts (#1385), in one owner-only file in the data folder: the URIs the session
/// subscribed to (so a restart, several a day, does not silently drop its notices) and the node version it last initialized or streamed
/// with (so a stream reopened after an update says the tool list changed). Written and read by hand, member by member: a member an
/// older file lacks reads as none (PILOT.md, Stored records), and nothing here is reflection over a type.
/// </summary>
internal sealed class McpStreamStore(string dataFolder)
{
    /// <summary>The file in the data folder.</summary>
    public const string FileName = "mcp-streams.json";

    private readonly object _gate = new();
    private Dictionary<string, (string? Version, string[]? Subscriptions)>? _rows;

    private string Path => System.IO.Path.Combine(dataFolder, FileName);

    /// <summary>The URIs <paramref name="name"/> had subscribed to; none when it had none.</summary>
    public string[] Subscriptions(string name)
    {
        lock (_gate)
        {
            return Rows().TryGetValue(name, out var row) ? row.Subscriptions ?? [] : [];
        }
    }

    /// <summary>The node version <paramref name="name"/> last initialized or streamed with, or null for none.</summary>
    public string? Version(string name)
    {
        lock (_gate)
        {
            return Rows().TryGetValue(name, out var row) ? row.Version : null;
        }
    }

    public void SetSubscriptions(string name, string[] uris)
    {
        lock (_gate)
        {
            var rows = Rows();
            rows.TryGetValue(name, out var row);
            Save(rows, name, (row.Version, uris));
        }
    }

    public void SetVersion(string name, string version)
    {
        lock (_gate)
        {
            var rows = Rows();
            rows.TryGetValue(name, out var row);
            if (row.Version != version)
            {
                Save(rows, name, (version, row.Subscriptions));
            }
        }
    }

    /// <summary>Forgets a name whose session is gone.</summary>
    public void Forget(string name)
    {
        lock (_gate)
        {
            var rows = Rows();
            if (rows.Remove(name))
            {
                Write(rows);
            }
        }
    }

    /// <summary>Forgets every name not in <paramref name="keep"/> (the names of the sessions that have a row); returns how many rows went.</summary>
    public int Prune(IReadOnlySet<string> keep)
    {
        lock (_gate)
        {
            var rows = Rows();
            var gone = rows.Keys.Where(name => !keep.Contains(name)).ToList();
            foreach (var name in gone)
            {
                rows.Remove(name);
            }
            if (gone.Count > 0)
            {
                Write(rows);
            }
            return gone.Count;
        }
    }

    private void Save(Dictionary<string, (string? Version, string[]? Subscriptions)> rows, string name, (string? Version, string[]? Subscriptions) row)
    {
        if (row.Version is null && row.Subscriptions is not { Length: > 0 })
        {
            rows.Remove(name);
        }
        else
        {
            rows[name] = row;
        }
        Write(rows);
    }

    private Dictionary<string, (string? Version, string[]? Subscriptions)> Rows()
    {
        if (_rows is not null)
        {
            return _rows;
        }
        var rows = new Dictionary<string, (string? Version, string[]? Subscriptions)>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(Path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var member in doc.RootElement.EnumerateObject().Where(m => m.Value.ValueKind == JsonValueKind.Object))
                    {
                        var version = member.Value.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                        string[]? uris = member.Value.TryGetProperty("subscriptions", out var s) && s.ValueKind == JsonValueKind.Array
                            ? [.. s.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString() ?? "")]
                            : null;
                        rows[member.Name] = (version, uris);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable: starts empty, and the next change writes it afresh.
        }
        return _rows = rows;
    }

    private void Write(Dictionary<string, (string? Version, string[]? Subscriptions)> rows)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            foreach (var (name, row) in rows.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                json.WriteStartObject(name);
                if (row.Version is not null)
                {
                    json.WriteString("version", row.Version);
                }
                if (row.Subscriptions is not null)
                {
                    json.WriteStartArray("subscriptions");
                    foreach (var uri in row.Subscriptions)
                    {
                        json.WriteStringValue(uri);
                    }
                    json.WriteEndArray();
                }
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        try
        {
            Directory.CreateDirectory(dataFolder);
            OwnerOnlyFile.WriteAllText(Path, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory only: the subscriptions of this run hold until the node restarts.
        }
    }
}
