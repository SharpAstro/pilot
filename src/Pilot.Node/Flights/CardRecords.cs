using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The closed cards the node took out of its live state (#2038), appended before the event that drops them to <c>cards/&lt;yyyy-MM&gt;.jsonl</c> in the node's data
/// folder, one <see cref="DroppedCardRow"/> per line, the month being the month the card was closed in. A command or page that asks for a card by id reads it from
/// here (<see cref="Find"/>). A crash between the append and the event leaves a line for a card still live, which the next drop of it appends again; the newest line wins.
/// </summary>
public sealed class CardRecords(string dataFolder) : ICardRecords
{
    private readonly object _gate = new();

    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    private string Folder => Path.Combine(dataFolder, "cards");

    private string FileOf(DateTimeOffset closed) => Path.Combine(Folder, $"{closed.UtcDateTime:yyyy-MM}.jsonl");

    /// <summary>Appends each card of <paramref name="cards"/> to its month's file.</summary>
    public void Save(IEnumerable<CardRow> cards, DateTimeOffset droppedAt)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Folder);
            foreach (var month in cards.GroupBy(c => FileOf(c.ClosedAt ?? c.At)))
            {
                File.AppendAllLines(month.Key, month.Select(c => JsonSerializer.Serialize(new DroppedCardRow { Card = c, DroppedAt = droppedAt }, PilotJsonContext.Default.DroppedCardRow)));
            }
        }
    }

    /// <summary>The kept card <paramref name="id"/> (exact id, else the one id that differs only in case), newest drop first, or null when none is kept.</summary>
    public DroppedCardRow? Find(string id)
    {
        if (string.IsNullOrEmpty(id) || !CardIds.IsCardId(id) || !Directory.Exists(Folder))
        {
            return null;
        }
        lock (_gate)
        {
            DroppedCardRow? caseless = null;
            foreach (var file in Directory.EnumerateFiles(Folder, "*.jsonl").OrderByDescending(f => f, StringComparer.Ordinal))
            {
                try
                {
                    // Read forward, one line at a time; only a line holding the whole quoted id is parsed (c1 never matches inside c123), and the last hit wins.
                    var quoted = $"\"id\":\"{id}\"";
                    DroppedCardRow? exact = null;
                    foreach (var line in File.ReadLines(file))
                    {
                        if (!line.Contains(quoted, StringComparison.OrdinalIgnoreCase) || JsonSerializer.Deserialize(line, PilotJsonContext.Default.DroppedCardRow) is not { } row)
                        {
                            continue;
                        }
                        if (row.Card.Id == id)
                        {
                            exact = row;
                        }
                        else if (string.Equals(row.Card.Id, id, StringComparison.OrdinalIgnoreCase))
                        {
                            caseless = row;
                        }
                    }
                    if (exact is not null)
                    {
                        return exact;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    Error.WriteLine($"cards: {Path.GetFileName(file)} is not read: {ex.Message}");
                }
            }
            return caseless;
        }
    }
}
