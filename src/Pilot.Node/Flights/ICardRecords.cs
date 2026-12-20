using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>Where the closed cards the node dropped from its live state are kept (#2038): <see cref="CardRecords"/> on disk, or an in-memory store in a scale test.</summary>
public interface ICardRecords
{
    /// <summary>Keeps each card of <paramref name="cards"/>; it is saved before the event that drops it.</summary>
    void Save(IEnumerable<CardRow> cards, DateTimeOffset droppedAt);

    /// <summary>The kept card <paramref name="id"/>, or null when none is kept.</summary>
    DroppedCardRow? Find(string id);
}
