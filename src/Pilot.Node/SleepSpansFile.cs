using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>One span the machine slept, as the node's own tick noticed it (#1889): from when the tick should have come to when it did.</summary>
public readonly record struct SleptSpan(DateTimeOffset From, DateTimeOffset To)
{
    /// <summary>How long of this span lies inside <paramref name="from"/> to <paramref name="to"/>; zero when they do not meet.</summary>
    public TimeSpan Overlap(DateTimeOffset from, DateTimeOffset to)
    {
        var start = From > from ? From : from;
        var end = To < to ? To : to;
        return end > start ? end - start : TimeSpan.Zero;
    }
}

/// <summary>
/// The spans the machine slept, kept as <c>slept-spans.json</c> in the node's data folder so a restart keeps them (#1889). Written whole and atomically;
/// a missing, broken or unreadable file reads as no spans. It is not part of the store (snapshot and journal).
/// </summary>
public sealed class SleepSpansFile(string file)
{
    private readonly object _lock = new();

    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The file, in <paramref name="dataFolder"/>.</summary>
    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "slept-spans.json");

    /// <summary>The spans kept, oldest first; none when the file is missing or broken.</summary>
    public SleptSpan[] Read()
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
            var spans = new List<SleptSpan>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("from", out var from) && from.TryGetDateTimeOffset(out var start)
                    && item.TryGetProperty("to", out var to) && to.TryGetDateTimeOffset(out var end) && end > start)
                {
                    spans.Add(new SleptSpan(start, end));
                }
            }
            return [.. spans.OrderBy(s => s.From)];
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException or FormatException)
        {
            return [];
        }
    }

    /// <summary>Writes <paramref name="spans"/>; a failed write says so on <see cref="Error"/> and changes nothing else.</summary>
    public void Save(IReadOnlyList<SleptSpan> spans)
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
                    foreach (var s in spans)
                    {
                        json.WriteStartObject();
                        json.WriteString("from", s.From);
                        json.WriteString("to", s.To);
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                }
                AtomicFile.Replace(temp, file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error.WriteLine($"slept spans: could not write {file}: {ex.Message}");
            }
        }
    }
}
