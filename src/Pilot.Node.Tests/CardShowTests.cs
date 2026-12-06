using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The <c>card-show</c> verb (PIL1716) against the in-memory node: one card by id, open or closed, with no snapshot.</summary>
public sealed class CardShowTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness _node = null!;

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartAsync(Ct);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    [Fact]
    public async Task AnOpenCardIsReturned()
    {
        var card = _node.State.RaiseCard(CardBin.ForYou, "test", "node", "Look at me");
        var found = await _node.Client.ShowCardAsync(card.Id, Ct);
        found.Refusal.ShouldBeNull();
        found.Card.ShouldNotBeNull().Id.ShouldBe(card.Id);
        found.Card.State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task AClosedCardIsReturnedToo()
    {
        var card = _node.State.RaiseCard(CardBin.ForYou, "test", "node", "Done already");
        _node.State.CloseCard(card.Id, "done", "test");
        var found = await _node.Client.ShowCardAsync(card.Id, Ct);
        found.Card.ShouldNotBeNull().State.ShouldNotBe(CardState.Open);
    }

    [Fact]
    public async Task AnIdInAnotherCaseIsFound()
    {
        var card = _node.State.RaiseCard(CardBin.ForYou, "test", "node", "Look at me");
        (await _node.Client.ShowCardAsync(card.Id.ToLowerInvariant(), Ct)).Card.ShouldNotBeNull().Id.ShouldBe(card.Id);
    }

    [Fact]
    public async Task AnUnknownIdIsRefusedWithWhatToDo()
    {
        var found = await _node.Client.ShowCardAsync("c9999", Ct);
        found.Card.ShouldBeNull();
        found.Refusal.ShouldNotBeNull().ShouldContain("c9999 is not on this node");
        found.Refusal.ShouldContain("--node <name>");
        found.Refusal.ShouldContain("pilot cards --all");
    }
}
