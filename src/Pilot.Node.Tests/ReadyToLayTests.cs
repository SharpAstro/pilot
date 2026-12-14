using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1839: a leg removed by anyone but the node that leaves every leg done and no PR open does not lay the flight; a For-you
/// ready-to-lay card offers Open the PR, and closes when a leg is planned or the PR opens.
/// </summary>
public sealed class ReadyToLayTests : LegCommanderTestsBase
{
    private Task<CommandResult> RemoveBy(string who, string leg = "render") =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.RemoveLeg, Target = Verbs.LegTarget("TIA1", leg), Args = ["wrong base"], Who = who }, Ct);

    private async Task DoneAndPlanned()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        _legs.Models = new RoleModels(null);
    }

    private IEnumerable<CardRow> Ready() => _state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.ReadyToLayKind);

    [Theory]
    [InlineData("me")]
    [InlineData("cli")]
    [InlineData("de1-investigate-tia2736")]
    public async Task RemovingTheLastPlannedLegByAnyoneButTheNodeOpensNoPrAndRaisesOneCard(string who)
    {
        await DoneAndPlanned();
        var head = Git(_state.Flights().Single().Worktree, "rev-parse", "HEAD");

        (await RemoveBy(who)).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);

        _github.Created.ShouldBeEmpty();
        Git(_state.Flights().Single().Worktree, "rev-parse", "HEAD").ShouldBe(head);
        _workers.Started.ShouldBeEmpty();
        var card = Ready().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldContain("render");
        card.Title.ShouldContain(who);
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.OpenPr);
    }

    [Fact]
    public async Task ALegPlannedNextClosesTheCardAndItsValidatorStarts()
    {
        await DoneAndPlanned();
        (await RemoveBy("me")).Ok.ShouldBeTrue();
        Ready().ShouldHaveSingleItem();

        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=render2", "goal=Draw it right", "done-when=The capture shows it")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);

        Ready().ShouldBeEmpty();
        _github.Created.ShouldBeEmpty();
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia1-render2-validator");
    }

    [Fact]
    public async Task PressingOpenThePrOpensItAndClosesTheCard()
    {
        await DoneAndPlanned();
        (await RemoveBy("me")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);
        _github.Created.ShouldBeEmpty();

        var choice = Ready().ShouldHaveSingleItem().Choices.Single();
        (await _legs.RunAsync(new CommandRequest { Verb = choice.Verb, Target = choice.Target, Who = "me" }, Ct)).Ok.ShouldBeTrue();

        _github.Created.ShouldHaveSingleItem();
        Ready().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARemoveByTheNodeStillOpensThePr()
    {
        await DoneAndPlanned();

        (await RemoveBy("node")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);

        Ready().ShouldBeEmpty();
        _github.Created.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARemoveThatLeavesAPlannedLegRaisesNoCard()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=docs", "goal=Write it up", "done-when=It reads")).Ok.ShouldBeTrue();

        (await RemoveBy("me")).Ok.ShouldBeTrue();

        Ready().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARemoveOnAFlightWhosePrIsOpenRaisesNoCard()
    {
        await DoneAndPlanned();
        _state.PutFlight(_state.Flights().Single() with { PullRequest = 7 });

        (await RemoveBy("me")).Ok.ShouldBeTrue();

        Ready().ShouldBeEmpty();
    }
}
