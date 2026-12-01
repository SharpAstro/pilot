using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #886: the card table's indexes (the open cards, the cards by kind and subject, the highest card numbers) are kept by its writers,
/// and what is read through them is what a scan of every card reads: after raises, closes, a cascade, and a restart that rebuilds them from
/// the journal and its snapshot.
/// </summary>
public sealed class CardIndexTests
{
    private static readonly string[] Kinds = ["leg-stale", "pr-ready", "checks-failed"];
    private static readonly string[] Subjects = ["flight/TIA1", "flight/TIA1/parser", "flight/TIA2", "node"];

    private static void ReadsAsAScan(NodeState state)
    {
        var all = state.Cards();
        state.Cards(openOnly: true).Select(c => c.Id).ShouldBe(all.Where(c => c.State == CardState.Open).Select(c => c.Id));
        foreach (var kind in Kinds)
        {
            foreach (var subject in Subjects)
            {
                state.CardsOf(kind, subject).Select(c => c.Id).ShouldBe(all.Where(c => c.Kind == kind && c.Subject == subject).Select(c => c.Id));
            }
        }
    }

    [Fact]
    public void TheIndexesReadAsAScanOfEveryCardAfterRaisesClosesAndARestart()
    {
        // Few deltas, so a restart reads a snapshot and the journal after it.
        var journal = new InMemoryJournal(maxDeltas: 8);
        var state = new NodeState(journal, TimeProvider.System);
        var raised = new List<CardRow>();
        for (var i = 0; i < 40; i++)
        {
            raised.Add(state.RaiseCard(i % 3 == 0 ? CardBin.Handled : CardBin.ForYou, Kinds[i % Kinds.Length], Subjects[i % Subjects.Length], $"card {i}", "d"));
        }
        ReadsAsAScan(state);

        // Closing a flight's cards takes its legs' too; one card closed by itself.
        state.CloseCardsAbout("flight/TIA1", "landed");
        state.CloseCard(raised.First(c => c.Subject == "node" && c.State == CardState.Open).Id, "done", "test").ShouldBeTrue();
        state.Cards(openOnly: true).ShouldNotContain(c => c.Subject.StartsWith("flight/TIA1", StringComparison.Ordinal));
        ReadsAsAScan(state);

        var restarted = new NodeState(journal, TimeProvider.System);
        ReadsAsAScan(restarted);
        restarted.Cards().Select(c => c.Id).ShouldBe(state.Cards().Select(c => c.Id));

        // A new card's id is one past the highest any card had, after the restart too.
        var highest = state.Cards().Select(c => c.Id).Where(id => id.StartsWith('c')).Max(id => int.Parse(id[1..], System.Globalization.CultureInfo.InvariantCulture));
        restarted.RaiseCard(CardBin.Handled, "leg-stale", "node", "one more", "d").Id.ShouldBe($"c{highest + 1}");
    }
}
