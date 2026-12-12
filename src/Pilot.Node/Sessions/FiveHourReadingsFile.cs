using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The 5-hour window's recent readings and the account they belong to, kept as <c>five-hour-readings.json</c> in the node's data folder so a
/// restart keeps the start gate's pace projection (#1459). Written whole and atomically; a missing, broken or unreadable file reads as no readings.
/// It is not part of the store (snapshot and journal).
/// </summary>
public sealed class FiveHourReadingsFile(string file)
{
    /// <summary>The most rows written: the node keeps 30 minutes of readings and the server read is paced at one per UsageApi.Every (2 minutes), so about 15 rows; with the file stand-in at one a minute 15 rows is 15 minutes, as long as RateLooksBack. Do not raise or lower it by guess.</summary>
    public const int MaxRows = 15;

    private readonly object _lock = new();

    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "five-hour-readings.json");

    /// <summary>The account (null when unknown) and the rows kept, oldest first; none when the file is missing or broken.</summary>
    public (string? Account, FiveHourReading[] Rows) Read()
    {
        try
        {
            if (!File.Exists(file))
            {
                return (null, []);
            }
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, []);
            }
            string? account = root.TryGetProperty("account", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var rows = new List<FiveHourReading>();
            if (root.TryGetProperty("readings", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("at", out var at) && at.TryGetDateTimeOffset(out var when)
                        && item.TryGetProperty("used", out var used) && used.TryGetDouble(out var percent)
                        && item.TryGetProperty("resets", out var resets) && resets.TryGetDateTimeOffset(out var reset))
                    {
                        rows.Add(new FiveHourReading(when, percent, reset));
                    }
                }
            }
            return (account, [.. rows.OrderBy(r => r.At)]);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException or FormatException)
        {
            return (null, []);
        }
    }

    /// <summary>Writes <paramref name="account"/> and the newest <see cref="MaxRows"/> of <paramref name="rows"/>; a failed write says so on <see cref="Error"/> and changes nothing else.</summary>
    public void Save(string? account, IReadOnlyList<FiveHourReading> rows)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
                var temp = file + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    json.WriteStartObject();
                    if (account is not null)
                    {
                        json.WriteString("account", account);
                    }
                    json.WriteStartArray("readings");
                    foreach (var r in rows.Skip(Math.Max(0, rows.Count - MaxRows)))
                    {
                        json.WriteStartObject();
                        json.WriteString("at", r.At);
                        json.WriteNumber("used", r.UsedPercent);
                        json.WriteString("resets", r.ResetsAt);
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                AtomicFile.Replace(temp, file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error.WriteLine($"five-hour readings: could not write {file}: {ex.Message}");
            }
        }
    }
}
