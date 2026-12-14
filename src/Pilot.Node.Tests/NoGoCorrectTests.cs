using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Pilot #1839: a no-go card offers Correct &lt;leg&gt;, which starts the planner told to correct that one leg, never remove then plan.</summary>
[Trait("Category", "Slow")]
public sealed class NoGoCorrectTests : LegCommanderTestsBase
{
    private LegRow L(string name) => _state.Legs("TIA1").Single(l => l.Name == name);

    private Task<CommandResult> Correct(string leg) => Leg(Verbs.PlanFlight, "flight/TIA1", Verbs.CorrectArg + leg);

    [Fact]
    public async Task CorrectStartsThePlannerWithTheLegsBriefTheReportAndTheRuleAgainstRemoveThenPlan()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { Validation = LegValidation.NoGo, ValidationReport = "Planet.cs is gone: ls src/Planet.cs" });

        (await Correct("parser")).Ok.ShouldBeTrue();

        var brief = _workers.Started.ShouldHaveSingleItem().Brief;
        brief.ShouldContain("## Correct parser");
        brief.ShouldContain(L("parser").Goal);
        brief.ShouldContain(L("parser").DoneWhen);
        brief.ShouldContain("Planet.cs is gone: ls src/Planet.cs");
        brief.ShouldContain("Plan no other leg");
        brief.ShouldContain("same name");
        brief.ShouldContain("--replaces parser");
        brief.ShouldContain("Never remove the leg and then plan");
        foreach (var item in L("parser").Checklist)
        {
            brief.ShouldContain(item.Text);
        }
    }

    [Fact]
    public async Task ACorrectionOfALegThatDoesNotExistIsRefusedWithWhy()
    {
        await FlightWithTwoLegs();

        var refused = await Correct("nope");

        refused.Error.ShouldBe("TIA1 has no leg nope to correct");
        _workers.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACorrectionOfALegThatIsNotPlannedIsRefusedWithWhy()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("render") with { State = LegState.Done });

        var refused = await Correct("render");

        refused.Error.ShouldBe("TIA1/render is done, not planned: only a planned leg is corrected");
        _workers.Started.ShouldBeEmpty();
    }
}
