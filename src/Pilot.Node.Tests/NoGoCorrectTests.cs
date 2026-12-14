using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Pilot #1839: a no-go card offers Correct &lt;leg&gt;, which starts the planner told to correct that one leg, never remove then plan.</summary>
public sealed class NoGoCorrectTests : LegCommanderTestsBase
{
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
    public async Task PressingTheNoGoCardsCorrectChoiceStartsThePlannerWithTheLegsBriefAndClosesTheCard()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        (await Leg(Verbs.StartLeg, "flight/TIA1/render")).Ok.ShouldBeTrue();
        (await Leg(Verbs.ValidateLeg, "flight/TIA1/render", "no-go", "Planet.cs is gone: ls src/Planet.cs")).Ok.ShouldBeTrue();
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == LegCommander.NoGoKind);
        _workers.Started.Clear();

        var answer = await NodeCommands().RunAsync(
            new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "cli" }, Ct);

        answer.Ok.ShouldBeTrue(answer.Error);
        var brief = _workers.Started.ShouldHaveSingleItem().Brief;
        brief.ShouldContain("## Correct render");
        brief.ShouldContain(L("render").Goal);
        brief.ShouldContain(L("render").DoneWhen);
        brief.ShouldContain("Planet.cs is gone: ls src/Planet.cs");
        brief.ShouldContain("same name");
        brief.ShouldContain("--replaces render");
        brief.ShouldContain("Never remove the leg and then plan");
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Id == card.Id);
    }

    // The node's command path a person's answer takes: the card's choice is run as its own verb, target and args.
    private NodeCommands NodeCommands()
    {
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        var services = new ServiceCollection();
        services.AddSingleton(_legs);
        services.AddSingleton(_flights);
        services.AddSingleton(new Watchtower(_state, _workers, (_, _) => throw new InvalidOperationException("the watchtower runs nothing here"), options, TimeProvider.System));
        services.AddSingleton(new RoleModels(null));
        return new NodeCommands(services.BuildServiceProvider(), _state);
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
