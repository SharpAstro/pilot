using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1839: a planned leg is corrected in one verb under the lock (plan-leg replaces=&lt;old&gt;), so a flight never has a moment
/// with no leg left to fly, in which the node lays it (merges main, opens the PR, starts a review) before the proof leg flew.
/// </summary>
public sealed class LegReplaceTests : LegCommanderTestsBase
{
    private Task<CommandResult> Replace(string name, string replaces) =>
        Leg(Verbs.PlanLeg, "flight/TIA1", $"name={name}", $"replaces={replaces}", "goal=Draw it right", "done-when=The capture shows it");

    private async Task OneDoneOnePlanned()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
    }

    [Fact]
    public async Task ReplacingTheLastPlannedLegNeverLaysTheFlightAndTheNewLegsValidatorIsNext()
    {
        await OneDoneOnePlanned();
        _legs.Models = new RoleModels(null);
        var head = Git(_state.Flights().Single().Worktree, "rev-parse", "HEAD");

        (await Replace("render2", "render")).Ok.ShouldBeTrue();
        await _legs.AdvanceAllAsync(Ct);

        _github.Created.ShouldBeEmpty();
        Git(_state.Flights().Single().Worktree, "rev-parse", "HEAD").ShouldBe(head);
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-tia1-render2-validator");
        _workers.Started.ShouldNotContain(w => w.Name.Contains("review", StringComparison.Ordinal));
        _state.Legs("TIA1").Select(l => l.Name).ShouldBe(["parser", "render2"]);
    }

    [Fact]
    public async Task TheNewLegHoldsTheOldOnesOrder()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=docs", "goal=Write it up", "done-when=It reads")).Ok.ShouldBeTrue();

        (await Replace("render2", "render")).Ok.ShouldBeTrue();

        _state.Legs("TIA1").OrderBy(l => l.Order).Select(l => (l.Name, l.Order)).ShouldBe([("parser", 1), ("render2", 2), ("docs", 3)]);
    }

    [Fact]
    public async Task AReplacedLegTakesTheOldOnesOrderWithOneHandledCard()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();
        var noGo = _state.RaiseCard(CardBin.Ring, LegCommander.NoGoKind, Verbs.LegTarget("TIA1", "render"), "NO-GO");
        var validating = _state.RaiseCard(CardBin.Handled, LegCommander.ValidatingKind, Verbs.LegTarget("TIA1", "render"), "validating");
        var cap = _state.RaiseCard(CardBin.ForYou, LegCommander.LegCapKind, Verbs.FlightTarget("TIA1"), "3 legs",
            choices: [new CardChoice { Label = "Remove render", Verb = Verbs.RemoveLeg, Target = Verbs.LegTarget("TIA1", "render") }]);
        var count = _state.Flights().Single().PlannedLegs;
        var legs = _state.Legs("TIA1").Length;

        (await Replace("render2", "render")).Ok.ShouldBeTrue();

        _state.Legs("TIA1").Length.ShouldBe(legs);
        _state.Flights().Single().PlannedLegs.ShouldBe(count);
        _state.Cards(openOnly: false).Single(c => c.Id == noGo.Id).State.ShouldNotBe(CardState.Open);
        _state.Cards(openOnly: false).Single(c => c.Id == validating.Id).State.ShouldNotBe(CardState.Open);
        _state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.PlannedKind).ShouldBeEmpty();
        var closedCap = _state.Cards(openOnly: false).Single(c => c.Id == cap.Id);
        closedCap.State.ShouldNotBe(CardState.Open);
        closedCap.Outcome.ShouldNotBeNull().ShouldStartWith(LegCommander.SupersededOutcome);
        var line = _state.Cards(openOnly: false).Where(c => c.Kind == LegCommander.LegReplacedKind).ShouldHaveSingleItem();
        line.Bin.ShouldBe(CardBin.Handled);
        line.Title.ShouldContain("render");
        line.Title.ShouldContain("render2");
        line.Title.ShouldContain("tests");
        _state.Cards(openOnly: false).Count(c => c.Kind == LegCommander.LegCapKind).ShouldBe(1);
    }

    [Fact]
    public async Task AReplacesNamingNoLegIsRefused()
    {
        await FlightWithTwoLegs();

        (await Replace("render2", "nothing")).Error.ShouldBe("TIA1 has no leg nothing to replace");

        _state.Legs("TIA1").Select(l => l.Name).ShouldBe(["parser", "render"]);
    }

    [Fact]
    public async Task AReplacesNamingALegThatIsNotPlannedIsRefusedNamingItsState()
    {
        await OneDoneOnePlanned();

        (await Replace("parser2", "parser")).Error.ShouldBe("TIA1/parser is done; only a planned leg is replaced");

        _state.Legs("TIA1").Select(l => l.Name).ShouldBe(["parser", "render"]);
    }

    [Fact]
    public async Task ANewNameThatIsAnotherExistingLegIsRefused()
    {
        await FlightWithTwoLegs();

        (await Replace("parser", "render")).Error.ShouldNotBeNull().ShouldContain("another leg");

        _state.Legs("TIA1").Select(l => l.Name).ShouldBe(["parser", "render"]);
    }

    [Fact]
    public async Task ReplacesEqualToTheNameIsAnOrdinaryReplan()
    {
        await FlightWithTwoLegs();

        (await Replace("render", "render")).Ok.ShouldBeTrue();

        _state.Legs("TIA1").Select(l => l.Name).ShouldBe(["parser", "render"]);
        L("render").Goal.ShouldBe("Draw it right");
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.LegReplacedKind);
    }
}
