using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The <c>card-show</c> verb (PIL1716) against the in-memory node: one card by id, open or closed, with no snapshot.</summary>
public sealed class CardShowTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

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
    public async Task TheNodesRefusalOfAnUnknownCardCarriesItsOwnWay()
    {
        // What a caller tells "not on this node" by: the way, not the words and not Ok: false alone (R3.1).
        var answer = await _node.Client.SendAsync(new CommandRequest { Verb = Verbs.CardShow, Target = Verbs.CardTarget("c9999"), Who = "test" }, Ct);
        answer.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        var result = answer.Response.ShouldNotBeNull();
        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.NotHere);
    }

    [Fact]
    public async Task AnOlderNodeThatKnowsNoCardShowIsNotARefusalOfTheCard()
    {
        // A node from before card-show (a ?node= peer not yet updated, or this machine's node still on the last release when a newer GUI starts from a
        // toast, as here) answers the verb as NodeState.Execute answers any verb it does not know: a 400 envelope carrying an Ok: false result with no way. The
        // card may well be there, and its snapshot would hold it, so the link keeps waiting: NodeRefused stays false, and the panel says nothing.
        await using var older = await RawNodeAsync(StatusCodes.Status400BadRequest, _node.State.Execute);
        using var client = new NodeClient(older.Socket);
        var found = await client.ShowCardAsync("c7", Ct);
        older.Answered.ShouldNotBeNull().Error.ShouldBe($"The node knows no verb {Verbs.CardShow}");
        older.Answered.Ok.ShouldBeFalse();
        found.Card.ShouldBeNull();
        found.NodeRefused.ShouldBeFalse();
        found.Refusal.ShouldNotBeNull().ShouldContain("knows no verb");
    }

    [Fact]
    public async Task AHandlerThatThrewIsNotARefusalOfTheCard()
    {
        // NodeApp answers a command whose handler threw with a 500 envelope carrying an Ok: false result, as here: no answer about the card either.
        await using var broken = await RawNodeAsync(StatusCodes.Status500InternalServerError,
            command => _node.State.Complete(command, $"{command.Verb} failed on the node: InvalidOperationException: the card state was being rebuilt"));
        using var client = new NodeClient(broken.Socket);
        var found = await client.ShowCardAsync("c7", Ct);
        found.Card.ShouldBeNull();
        found.NodeRefused.ShouldBeFalse();
        found.Refusal.ShouldNotBeNull().ShouldContain("failed on the node");
    }

    /// <summary>
    /// A raw handler on a socket of its own in this process standing in for a node that answers every command as <paramref name="answer"/> says, in the
    /// node's own envelope with <paramref name="status"/>, as NodeApp sends a refused command (no older node is started).
    /// </summary>
    private async Task<RawNode> RawNodeAsync(int status, Func<CommandRequest, CommandResult> answer)
    {
        var socket = Path.Combine(_node.Folder, "raw.sock");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socket));
        var app = builder.Build();
        var raw = new RawNode(app, socket);
        app.Run(async http =>
        {
            var command = await http.Request.ReadFromJsonAsync(PilotJsonContext.Default.CommandRequest, http.RequestAborted);
            var result = answer(command.ShouldNotBeNull());
            raw.Answered = result;
            http.Response.StatusCode = status;
            await http.Response.WriteAsJsonAsync(ResponseEnvelope<CommandResult>.Fail(result.Error ?? "refused", status, result), PilotJsonContext.Default.ResponseEnvelopeCommandResult, cancellationToken: http.RequestAborted);
        });
        await app.StartAsync(Ct);
        return raw;
    }

    private sealed class RawNode(WebApplication app, string socket) : IAsyncDisposable
    {
        /// <summary>The socket it listens on.</summary>
        public string Socket => socket;

        /// <summary>The result it last sent.</summary>
        public CommandResult? Answered { get; set; }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ARequestRefusedWithNoCommandResultIsNotTheNodesRefusal()
    {
        // A machine that the node does not let in gets its 403 envelope, which carries no CommandResult: that says nothing about the card.
        var port = FreePort();
        await using var lan = await NodeHarness.StartAsync(Ct, lanPort: port);
        var card = lan.State.RaiseCard(CardBin.ForYou, "test", "node", "Look at me");
        using var machine = new PairedTestMachine();
        using var remote = await machine.AsStrangerAsync(lan);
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
