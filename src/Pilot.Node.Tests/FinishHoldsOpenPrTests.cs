using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node does not open a flight's PR while a finish-leg of the same flight is out (#1982 ask 2): the finish takes the leg-end mark when it is
/// asked, the node's own open-pr is refused busy under it, and a sweep leaves no miss. In memory on the fake clock and fake git: no process, no wait.
/// </summary>
public sealed class FinishHoldsOpenPrTests : ReviewTestsBase
{
    private bool _armed;

    private CardRow[] StepCards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind)];

    private async Task<string> RemoteBranchesAsync(FlightRow flight) =>
        (await _git.RunAsync(["ls-remote", "--heads", "origin", flight.Branch], Repo, Ct)).Output;

    // Runs once, inside the finish's own check (its off-lock part), what the test hands it.
    private void InsideTheFinish(FlightRow flight, Func<Task> what)
    {
        // The finish runs the leg's check only when the leg has one.
        _state.PutLeg(_state.Legs(flight.Code).Single(l => l.Name == "parser") with { Check = "dotnet test" });
        _checks.OnRun = async () =>
        {
            if (_armed)
            {
                _armed = false;
                await what();
            }
        };
        _armed = true;
    }

    // The mark a finish takes when it is asked. A finish's own check holds the flight's calls, so an open-pr asked from inside it would wait on itself:
    // the test takes the mark by hand and asks the open-pr while it is held, which is the state the finish leaves for the whole of its run.
    private void TakeTheMark(FlightRow flight) => Private("MarkLegEndChecking", flight.Code);

    private void DropTheMark(FlightRow flight) => Private("ClearLegEndChecking", flight.Code);

    private void Private(string method, string code) =>
        (typeof(LegCommander).GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"LegCommander has no {method}"))
        .Invoke(_legs, [code]);

    private Task<CommandResult> OpenPr(FlightRow flight, string who) =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.OpenPr, Target = Verbs.FlightTarget(flight.Code), Who = who }, Ct);

    [Fact]
    public async Task ANodeOpenPrWhileAFinishOfTheSameFlightIsOutIsRefusedBusyWithNoPushAndNoCreate()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var remoteBefore = await RemoteBranchesAsync(flight);
        TakeTheMark(flight);

        var refused = await OpenPr(flight, LegWatch.Who);

        refused.Ok.ShouldBeFalse();
        refused.Way.ShouldBe(RefusalWays.Busy);
        refused.Error.ShouldNotBeNull().ShouldContain("having a leg finished");
        _github.Created.ShouldBeEmpty();
        (await RemoteBranchesAsync(flight)).ShouldBe(remoteBefore);

        DropTheMark(flight);
        ((await OpenPr(flight, LegWatch.Who)).Error ?? "").ShouldNotContain("having a leg finished");
    }

    [Fact]
    public async Task APersonsOpenPrWhileTheMarkIsHeldIsNotRefusedForTheMark()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        TakeTheMark(flight);

        var result = await OpenPr(flight, "controller");

        (result.Error ?? "").ShouldNotContain("having a leg finished");
    }

    [Fact]
    public async Task ASweepInsideAFinishLeavesNoNextStepCardAndNoNotedMiss()
    {
        NodeAdvances();
        var flight = await NewFlight("1", "parser");
        InsideTheFinish(flight, async () => await _legs.AdvanceFlightAsync(flight.Code, Ct));

        await Fly(flight, "parser");

        StepCards().ShouldBeEmpty();
        _legs.MissedOnceOf(flight.Code).ShouldBeNull();
    }

    [Fact]
    public async Task TheFinishOfTheLastLegOpensThePrByItsOwnAdvanceWithOneCreateAndNoCard()
    {
        NodeAdvances();
        var flight = await NewFlight("1", "parser");

        await Fly(flight, "parser");
        await Started(_legs, flight.Code);

        _github.Created.Count.ShouldBe(1);
        F(flight.Code).PullRequest.ShouldNotBeNull();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFinishCancelledBeforeItTakesTheLockLeavesNoMarkBehind()
    {
        NodeAdvances();
        var flight = await NewFlight("1", "parser");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => _legs.RunAsync(
            new CommandRequest { Verb = Verbs.FinishLeg, Target = Verbs.LegTarget(flight.Code, "parser"), Args = ["done", "x"], Who = "controller" }, cancelled.Token));

        _legs.WillStartItself(flight.Code, "parser").ShouldBeTrue();
    }
}
