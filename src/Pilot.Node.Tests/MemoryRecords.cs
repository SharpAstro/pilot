using System.Collections.Concurrent;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

/// <summary>An in-memory <see cref="ICardRecords"/> for the scale tests: keeps what was saved, writes no file. The disk class is proved by the small disk tests and StateBoundTests (Slow).</summary>
internal sealed class MemoryCardRecords : ICardRecords
{
    private readonly ConcurrentDictionary<string, DroppedCardRow> _rows = new(StringComparer.Ordinal);

    public bool Has(string id) => _rows.ContainsKey(id);

    public void Save(IEnumerable<CardRow> cards, DateTimeOffset droppedAt)
    {
        foreach (var card in cards)
        {
            _rows[card.Id] = new DroppedCardRow { Card = card, DroppedAt = droppedAt };
        }
    }

    public DroppedCardRow? Find(string id) => _rows.TryGetValue(id, out var row) ? row : null;
}

/// <summary>An in-memory <see cref="IJobRecords"/> for the scale tests: keeps what was saved, writes no file.</summary>
internal sealed class MemoryJobRecords : IJobRecords
{
    private readonly ConcurrentDictionary<string, JobRow> _rows = new(StringComparer.Ordinal);

    public bool Has(string id) => _rows.ContainsKey(id);

    public void Save(IEnumerable<JobRow> rows)
    {
        foreach (var row in rows)
        {
            _rows[row.Id] = row;
        }
    }

    public JobRow? Read(string id) => _rows.TryGetValue(id, out var row) ? row : null;
}
