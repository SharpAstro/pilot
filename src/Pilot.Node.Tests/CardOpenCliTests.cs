using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary><c>pilot card open</c> (#1484) through the CLI against the in-memory node, with a launcher that records the link: no process starts.</summary>
public sealed class CardOpenCliTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness _node = null!;
    private readonly List<string> _launched = [];

    public async ValueTask InitializeAsync()
    {
        _node = await NodeHarness.StartAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
    }

    private Task Record(string link)
    {
        _launched.Add(link);
        return Task.CompletedTask;
    }

    private async Task<(int Exit, string Said)> Pilot(params string[] args)
    {
        // Set here, in the test's own async flow: an AsyncLocal set in InitializeAsync does not reach the test body.
        PilotCommand.LinkLauncherOverride = Record;
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _node.Folder, output, error, Ct);
        return (exit, output.ToString() + error);
    }

    private CardRow Raise(string title) => _node.State.RaiseCard(CardBin.ForYou, "test", "node", title);

    [Fact]
    public async Task AnOpenCardLaunchesItsLinkAndExitsZero()
    {
        var card = Raise("Look at me");
        var (exit, said) = await Pilot("card", "open", card.Id);
        exit.ShouldBe(0, said);
        _launched.ShouldBe([$"pilot://card/{card.Id}"]);
    }

    [Fact]
    public async Task ACardNamedInAnotherCaseIsFound()
    {
        var card = Raise("Look at me");
        (await Pilot("card", "open", card.Id.ToLowerInvariant())).Exit.ShouldBe(0);
        _launched.ShouldBe([ToastLink.ForCard(card.Id)]);
    }

    [Fact]
    public async Task ACardOfAnotherNodeCarriesTheNodeInTheLink()
    {
        var card = Raise("Look at me");
        var snapshot = new SnapshotEvent { Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "test", Sessions = [], Notes = [], Cards = [.. _node.State.Cards()] };
        var exit = await PilotCommand.CardOpenAsync(snapshot, card.Id, "DE1", Record, new StringWriter(), new StringWriter());
        exit.ShouldBe(0);
        _launched.ShouldBe([$"pilot://card/{card.Id}?node=DE1"]);
    }

    [Fact]
    public async Task AClosedCardLaunchesNothingAndSaysSo()
    {
        var card = Raise("Done already");
        _node.State.CloseCard(card.Id, "done", "test");
        var (exit, said) = await Pilot("card", "open", card.Id);
        exit.ShouldBe(1);
        said.ShouldContain($"Card {card.Id} is closed already; nothing is left to do on it.");
        _launched.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnknownIdLaunchesNothingAndSaysTheNodeDoesNotKnowIt()
    {
        var (exit, said) = await Pilot("card", "open", "c9999");
        exit.ShouldBe(1);
        said.ShouldContain("not on this node");
        _launched.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALinkNothingOpensSaysSoWithTheLinkAndExitsOne()
    {
        // R1.6: no handler for pilot: (or no xdg-open) makes Process.Start throw; the command says so and gives the link instead of a stack trace.
        var card = Raise("Look at me");
        var snapshot = new SnapshotEvent { Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "test", Sessions = [], Notes = [], Cards = [.. _node.State.Cards()] };
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.CardOpenAsync(snapshot, card.Id, null,
            _ => throw new System.ComponentModel.Win32Exception("Application not found"), output, error);
        exit.ShouldBe(1);
        error.ToString().ShouldContain($"could not open pilot://card/{card.Id}");
        error.ToString().ShouldContain("Application not found");
        output.ToString().ShouldBeEmpty();
    }

    [Fact]
    public void AnIdNeedingEscapingIsEscaped()
    {
        var link = ToastLink.ForCard("a b/c?d", "DE 1");
        link.ShouldBe("pilot://card/a%20b%2Fc%3Fd?node=DE%201");
        ToastLink.TryReadPayload(Uri.UnescapeDataString("card/" + Uri.EscapeDataString("a b/c?d")), out var id).ShouldBeTrue();
        id.ShouldBe("a b/c?d");
    }
}
