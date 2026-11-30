using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Tests;

/// <summary>
/// Cards with ids the node does not mint yet (the flight-relative PIL1410c3): a journal that opens on a snapshot holding them, for a
/// <see cref="NodeState"/> or a <see cref="NodeHarness"/> to start on.
/// </summary>
internal static class CardSeeds
{
    public static CardRow Card(string id, DateTimeOffset at, CardState state = CardState.Open, string kind = "test-card", string subject = "node", string title = "t", string? detail = null, CardChoice[]? choices = null) => new()
    {
        Id = id,
        Bin = CardBin.ForYou,
        Kind = kind,
        Subject = subject,
        Title = title,
        Detail = detail,
        Choices = choices ?? [],
        At = at,
        State = state,
        Outcome = state == CardState.Closed ? "closed" : null,
        ClosedBy = state == CardState.Closed ? "node" : null,
        ClosedAt = state == CardState.Closed ? at : null,
    };

    public static InMemoryJournal Journal(TimeProvider time, params CardRow[] cards)
    {
        var snapshot = new NodeState(new InMemoryJournal(), time).Snapshot() with { Cards = cards };
        var journal = new InMemoryJournal();
        journal.Append(snapshot, JsonSerializer.SerializeToUtf8Bytes<NodeEvent>(snapshot, PilotJsonContext.Default.NodeEvent));
        return journal;
    }

    public static NodeState State(TimeProvider time, params CardRow[] cards) => new(Journal(time, cards), time);
}
