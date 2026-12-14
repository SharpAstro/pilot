using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1839: a leg removed by anyone but the node that leaves every leg done and no PR open does not lay the flight; a For-you
/// ready-to-lay card offers Open the PR, and closes when a leg is planned or the PR opens.
/// </summary>
public sealed class ReadyToLayTests : ReviewTestsBase
{
    private Task<CommandResult> Plan(string code, string name) =>
        Run(Verbs.PlanLeg, Verbs.FlightTarget(code), "controller", $"name={name}", "goal=Do it", "done-when=It is done", "item=The step");

    // A flight whose parser leg is done and whose render leg is still planned, the node advancing as a real one does.
    private async Task<FlightRow> DoneAndPlanned()
    {
        NodeAdvances();
        var flight = await NewFlight("1", "parser");
        (await Plan(flight.Code, "render")).Ok.ShouldBeTrue();
        await Fly(flight, "parser");
        return flight;
    }

    private Task<CommandResult> RemoveBy(FlightRow flight, string who) =>
        Run(Verbs.RemoveLeg, Verbs.LegTarget(flight.Code, "render"), who, "wrong base");

    private IEnumerable<CardRow> Ready() => _state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.ReadyToLayKind);

    [Theory]
    [InlineData("me")]
    [InlineData("cli")]
    [InlineData("de1-investigate-tia2736")]
    public async Task ARemoveByAPersonOrSessionOfTheLastPlannedLegRaisesOneCardAndOpensNoPr(string who)
    {
        var flight = await DoneAndPlanned();
        var started = _workers.Started.Count;
        var head = Git(flight.Worktree, "rev-parse", "HEAD");

        (await RemoveBy(flight, who)).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);

        _github.Created.ShouldBeEmpty();
        Git(flight.Worktree, "rev-parse", "HEAD").ShouldBe(head);
        _workers.Started.Count.ShouldBe(started);
        _workers.Started.ShouldNotContain(w => w.Name.Contains("review", StringComparison.Ordinal));
        var card = Ready().ShouldHaveSingleItem();
        card.Kind.ShouldBe("ready-to-lay");
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldContain("render");
        card.Title.ShouldContain(who);
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.OpenPr);
    }

    [Fact]
    public async Task ALegPlannedNextClosesTheCardAndNoPrOpens()
    {
        var flight = await DoneAndPlanned();
        (await RemoveBy(flight, "me")).Ok.ShouldBeTrue();
        Ready().ShouldHaveSingleItem();

        (await Plan(flight.Code, "render2")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);

        Ready().ShouldBeEmpty();
        _github.Created.ShouldBeEmpty();
        _workers.Started.ShouldContain(w => w.Name.Contains("render2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PressingOpenThePrOpensItAndClosesTheCard()
    {
        var flight = await DoneAndPlanned();
        (await RemoveBy(flight, "me")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);
        _github.Created.ShouldBeEmpty();

        var choice = Ready().ShouldHaveSingleItem().Choices.Single();
        (await Run(choice.Verb, choice.Target, "me")).Error.ShouldBeNull();

        _github.Created.ShouldHaveSingleItem();
        Ready().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARemoveByTheNodeStillOpensThePr()
    {
        var flight = await DoneAndPlanned();

        (await RemoveBy(flight, "node")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);

        Ready().ShouldBeEmpty();
        _github.Created.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARemoveThatLeavesAPlannedLegRaisesNoCard()
    {
        var flight = await DoneAndPlanned();
        (await Plan(flight.Code, "docs")).Ok.ShouldBeTrue();

        (await RemoveBy(flight, "me")).Ok.ShouldBeTrue();

        Ready().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARemoveOnAFlightWhosePrIsOpenRaisesNoCard()
    {
        var flight = await DoneAndPlanned();
        _state.PutFlight(_state.Flights().Single(f => f.Code == flight.Code) with { PullRequest = 7 });

        (await RemoveBy(flight, "me")).Ok.ShouldBeTrue();

        Ready().ShouldBeEmpty();
    }
}
