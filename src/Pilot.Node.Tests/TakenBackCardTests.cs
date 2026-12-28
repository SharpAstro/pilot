using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #2220: a session dismisses a card that it raised itself, a ring too, and nobody else's. The card reads taken back, not dismissed, so the
/// same title raised again is a new card. A node in memory: no real process.
/// </summary>
public sealed class TakenBackCardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Worker = "de1-tia1-parser";
    private const string Investigating = "de1-investigate-tia1";

    private static async Task<NodeHarness> StartAsync()
    {
        var node = await NodeHarness.StartAsync(Ct, machine: "DE1");
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/TIA1", Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
        });
        node.State.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, Worker = Worker });
        return node;
    }

    private static async Task<string?> SendAsync(NodeHarness node, string verb, string target, string who, string? sessionId = null, params string[] args) =>
        (await node.Client.SendAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who, Agent = true, SessionId = sessionId }, Ct)).Response.ShouldNotBeNull().Error;

    private static async Task<CardRow> RaiseAsync(NodeHarness node, string who, string bin, string title = "Look at this", string? sessionId = null)
    {
        (await SendAsync(node, Verbs.Raise, "flight/TIA1", who, sessionId, bin, title, "see job j1")).ShouldBeNull();
        return node.State.Cards(openOnly: true).First(c => c.Title == title);
    }

    private static Task<string?> DismissAsync(NodeHarness node, CardRow card, string who, string? sessionId = null) =>
        SendAsync(node, Verbs.Dismiss, Verbs.CardTarget(card.Id), who, sessionId, "it is out of date");

    [Theory]
    [InlineData(Worker, "for-you")]
    [InlineData(Worker, "ring")]
    [InlineData(Investigating, "for-you")]
    [InlineData("de1-watchtower", "ring")]
    public async Task ASessionTakesBackACardOfItsOwnAndTheSameTitleIsANewCard(string who, string bin)
    {
        await using var node = await StartAsync();
        var card = await RaiseAsync(node, who, bin);
        card.RaisedBy.ShouldNotBeNull().Name.ShouldBe(who);

        (await DismissAsync(node, card, who)).ShouldBeNull();

        var closed = node.State.FindCard(card.Id).ShouldNotBeNull();
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldStartWith("taken back");
        var again = await RaiseAsync(node, who, bin);
        again.Id.ShouldNotBe(card.Id);
        again.State.ShouldBe(CardState.Open);
    }

    [Theory]
    [InlineData(Worker)]
    [InlineData(Investigating)]
    public async Task ASessionIsStillRefusedAnotherSessionsCard(string who)
    {
        await using var node = await StartAsync();
        var card = await RaiseAsync(node, "de1-watchtower", "ring");

        (await DismissAsync(node, card, who)).ShouldNotBeNull();

        node.State.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open);
    }

    [Theory]
    [InlineData(Worker)]
    [InlineData(Investigating)]
    public async Task ACardTheNodeRaisedIsNeverTakenBack(string who)
    {
        await using var node = await StartAsync();
        var card = node.State.RaiseCard(CardBin.Ring, "pr-red", "flight/TIA1", "TIA1's checks are red");

        (await DismissAsync(node, card, who)).ShouldNotBeNull();

        node.State.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task ALaterSessionOfTheSameNameDoesNotTakeBackTheEarlierOnesRing()
    {
        await using var node = await StartAsync();
        var card = await RaiseAsync(node, Worker, "ring", sessionId: "11111111-0000-4000-8000-000000000000");

        (await DismissAsync(node, card, Worker, "22222222-0000-4000-8000-000000000000")).ShouldNotBeNull();
        (await DismissAsync(node, card, Worker, "11111111-0000-4000-8000-000000000000")).ShouldBeNull();
    }
}
