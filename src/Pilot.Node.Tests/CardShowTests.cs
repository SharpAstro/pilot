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
        found.NodeRefused.ShouldBeTrue();
        found.Refusal.ShouldNotBeNull().ShouldContain("c9999 is not on this node");
        found.Refusal.ShouldContain("--node <name>");
        found.Refusal.ShouldContain("pilot cards --all");
    }

    [Fact]
    public async Task ARequestRefusedWithNoCommandResultIsNotTheNodesRefusal()
    {
        // A LAN client with no grant gets the node's 403 envelope, which carries no CommandResult: that says nothing about the card.
        var port = FreePort();
        await using var lan = await NodeHarness.StartAsync(Ct, lanPort: port);
        var card = lan.State.RaiseCard(CardBin.ForYou, "test", "node", "Look at me");
        using var remote = NodeClient.Remote($"127.0.0.1:{port}");
        var found = await remote.ShowCardAsync(card.Id, Ct);
        found.Card.ShouldBeNull();
        found.NodeRefused.ShouldBeFalse();
        found.Refusal.ShouldNotBeNull().ShouldContain("needs a grant");
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
