using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A go-around that was accepted and cannot start yet is stored on its leg and starts by itself when the wait ends (pilot #1993): the
/// answer is not lost when the flight is held or on hold at the sweep, or when the node is restarted.
/// </summary>
public sealed class PendingRoundTests : ReviewTestsBase
{
    private const string Words = "try again with the fix in place";

    private string Parser(string code) => $"du1-{code.ToLowerInvariant()}-parser";

    private LegRow Leg(string code) => _state.Legs(code).Single(l => l.Name == "parser");

    private int Starts(string code) => _workers.Started.Count(w => w.Name == Parser(code));

    private async Task<FlightRow> FailedParser()
    {
        var flight = await NewFlight("1", "parser");
        (await Run(Verbs.StartLeg, Verbs.LegTarget("TIA1", "parser"), "controller")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);
        var worker = Leg("TIA1").Worker.ShouldNotBeNull();
        (await Run(Verbs.FinishLeg, Verbs.LegTarget("TIA1", "parser"), worker, "failed", "lost my way")).Error.ShouldBeNull();
        return F("TIA1");
    }

    // A flight with no legs, to be waited for: it lands with no PR.
    private async Task<string> Other(string issue)
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", issue, "Flight " + issue)).Ok.ShouldBeTrue();
        return $"TIA{issue}";
    }

    private async Task Connect(string waiting, string on) =>
        (await Run(Verbs.Connect, Verbs.FlightTarget(waiting), "controller", on)).Error.ShouldBeNull();

    private async Task Land(string code) => (await Run(Verbs.Land, Verbs.FlightTarget(code), "controller")).Error.ShouldBeNull();

    private async Task<CommandResult> GoAround(string code, string who = "controller") =>
        await Run(Verbs.GoAround, Verbs.LegTarget(code, "parser"), who, Words);

    private async Task Sweep(LegCommander? legs = null)
    {
        var on = legs ?? _legs;
        await on.AdvanceAllAsync(Ct);
        await Started(on, "TIA1");
    }

    // One repo, one flight at a time, and another flight already flying: a fresh worker waits at admission.
    private async Task RepoTaken()
    {
        var settings = NodeSettings.With(new NodeSettings(), "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(settings);
        await NewFlight("2", "other");
        Occupy();
    }

    private void Occupy() => _state.PutLeg(_state.Legs("TIA2").Single() with
    {
        State = LegState.Flying, Worker = "du1-tia2-other", StartedAt = DateTimeOffset.UtcNow,
    });

    // The repo is free again: the other flight is gone, or it would take the place first, as admission orders them.
    private void Free() => _state.PutFlight(F("TIA2") with { State = FlightState.Landed });

    private void SentOnceWithTheWords(int roundsBefore = 0)
    {
        Starts("TIA1").ShouldBe(2, "one start before the go-around and one round");
        Leg("TIA1").State.ShouldBe(LegState.Flying);
        Leg("TIA1").GoArounds.ShouldBe(roundsBefore + 1);
        Leg("TIA1").PendingRound.ShouldBeNull();
        _workers.Started.Last().Brief.ShouldContain(Words);
    }

    [Fact]
    public async Task AGoAroundAnsweredWhileTheFlightIsHeldStartsOnceWhenTheOtherFlightLands()
    {
        await FailedParser();
        var other = await Other("3");
        await Connect("TIA1", other);
        F("TIA1").State.ShouldBe(FlightState.Held);

        var answer = await GoAround("TIA1");

        answer.Error.ShouldBeNull();
        answer.Made.ShouldNotBeNull().ShouldContain("TIA3");
        await Sweep();
        Starts("TIA1").ShouldBe(1);
        Leg("TIA1").PendingRound.ShouldNotBeNull().Args.ShouldBe([Words]);
        Open().ShouldNotContain(c => c.Kind == "leg-failed");

        await Land(other);
        await Sweep();
        await Sweep();

        SentOnceWithTheWords();
    }

    [Fact]
    public async Task AGoAroundWaitingAtAdmissionWhoseFlightTurnsHeldStartsAfterTheLand()
    {
        await FailedParser();
        await RepoTaken();
        (await GoAround("TIA1")).Error.ShouldBeNull();
        Leg("TIA1").PendingRound.ShouldNotBeNull();
        var other = await Other("3");
        await Connect("TIA1", other);
        Free();

        await Sweep();

        Starts("TIA1").ShouldBe(1);
        Leg("TIA1").PendingRound.ShouldNotBeNull();

        await Land(other);
        await Sweep();

        SentOnceWithTheWords();
    }

    [Fact]
    public async Task AWaitingRoundSurvivesARestartedCommander()
    {
        await FailedParser();
        var other = await Other("3");
        await Connect("TIA1", other);
        (await GoAround("TIA1")).Error.ShouldBeNull();

        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        var restarted = new LegCommander(_state, _workers, _checks, _github, _git, new Planes(_git), _flights, options, _clock) { SelfFinishGrace = TimeSpan.FromMilliseconds(1) };
        await Land(other);
        await Sweep(restarted);

        SentOnceWithTheWords();
    }

    [Fact]
    public async Task ARoundWaitingWhenTheOwnerHoldsTheFlightStartsAfterTheRelease()
    {
        await FailedParser();
        await RepoTaken();
        (await GoAround("TIA1")).Error.ShouldBeNull();
        (await Run(Verbs.Ground, Verbs.FlightTarget("TIA1"), "controller", "wait for me")).Error.ShouldBeNull();
        Free();

        await Sweep();

        Starts("TIA1").ShouldBe(1);
        Leg("TIA1").PendingRound.ShouldNotBeNull();
        F("TIA1").Queued.ShouldBeNull("a flight on hold waits for no repo");
        // A new one is refused while the hold stands, as before.
        (await GoAround("TIA1")).Error.ShouldNotBeNull().ShouldContain("on hold");

        (await Run(Verbs.Unground, Verbs.FlightTarget("TIA1"), "controller")).Error.ShouldBeNull();
        await Sweep();

        SentOnceWithTheWords();
    }

    [Fact]
    public async Task ARoundRefusedForItsCapRaisesTheLegFailedCardAgainWithTheReason()
    {
        await FailedParser();
        var other = await Other("3");
        await Connect("TIA1", other);
        (await GoAround("TIA1", LegWatch.Who)).Error.ShouldBeNull();
        _state.PutLeg(Leg("TIA1") with { GoArounds = _legs.Models.MaxGoArounds });

        await Land(other);
        await Sweep();

        Starts("TIA1").ShouldBe(1);
        Leg("TIA1").PendingRound.ShouldBeNull();
        var card = Open().Single(c => c.Kind == "leg-failed");
        card.Detail.ShouldNotBeNull().ShouldContain("the cap is");
        card.Detail.ShouldContain(Words);
        card.Choices.ShouldContain(c => c.Verb == Verbs.GoAround);
    }

    [Fact]
    public async Task AWaitingRoundOfALandedFlightIsSaidAsDroppedAndNothingStarts()
    {
        await FailedParser();
        var other = await Other("3");
        await Connect("TIA1", other);
        (await GoAround("TIA1")).Error.ShouldBeNull();

        _state.PutFlight(F("TIA1") with { State = FlightState.Landed, Connections = [] });
        await Sweep();

        Starts("TIA1").ShouldBe(1);
        Leg("TIA1").PendingRound.ShouldBeNull();
        _state.Cards().Single(c => c.Kind == LegCommander.RoundDroppedKind).Detail.ShouldNotBeNull().ShouldContain(Words);
    }

    [Fact]
    public async Task ALegWithAWaitingRoundIsNotRemoved()
    {
        await FailedParser();
        var other = await Other("3");
        await Connect("TIA1", other);
        (await GoAround("TIA1")).Error.ShouldBeNull();

        (await Run(Verbs.RemoveLeg, Verbs.LegTarget("TIA1", "parser"), "controller")).Error.ShouldNotBeNull().ShouldContain("only a planned leg");

        Leg("TIA1").PendingRound.ShouldNotBeNull();
    }

    [Fact]
    public async Task ARoundFromAMachineThatMayNoLongerCommandIsNotSentAndTheCardIsRaisedAgain()
    {
        await FailedParser();
        var other = await Other("3");
        await Connect("TIA1", other);
        var asked = new CommandRequest { Verb = Verbs.GoAround, Target = Verbs.LegTarget("TIA1", "parser"), Args = [Words], Who = "SE1/gui", Grant = "SE1", Machine = "key" };
        (await _legs.RunAsync(asked, Ct)).Error.ShouldBeNull();
        _legs.MayCommand = (_, _) => Task.FromResult(false);

        await Land(other);
        await Sweep();

        Starts("TIA1").ShouldBe(1);
        Leg("TIA1").PendingRound.ShouldBeNull();
        Open().Single(c => c.Kind == "leg-failed").Detail.ShouldNotBeNull().ShouldContain("SE1 may no longer command this node");
    }

    [Fact]
    public async Task ALandedFollowUpSendsNoSecondRoundBesideTheWaitingOne()
    {
        await FailedParser();
        var followUp = new CrossRepoFollowUp
        {
            Repo = "SharpAstro/Drawboard.Core", Issue = 5, Title = "Fix the thing", Package = true, Flight = "COR1", Node = "this node",
            At = Leg("TIA1").FinishedAt.ShouldNotBeNull().AddMinutes(-1),
        };
        _state.PutFlight(F("TIA1") with { State = FlightState.Held, Connections = ["COR1"], RepoFollowUps = [followUp] });
        (await GoAround("TIA1")).Error.ShouldBeNull();
        var core = new FlightRow
        {
            Code = "COR1", Repo = "Drawboard.Core", RepoPath = Path.Combine(_root, "Core"), Issue = 5, Branch = "flight/cor1",
            Worktree = Path.Combine(_root, "Core", "COR1"), Base = "main", State = FlightState.Landed, CreatedAt = DateTimeOffset.UtcNow,
        };
        _state.PutFlight(core);
        _state.PutFlight(F("TIA1") with { State = FlightState.Flying, Connections = [] });

        await new LegWatch(_state, (c, ct) => _legs.RunAsync(c, ct), _clock).LookAsync(Ct);
        await Sweep();
        await Sweep();

        SentOnceWithTheWords();
        F("TIA1").RepoFollowUps.Single().Resumed.ShouldNotBeNull();
    }

    [Fact]
    public async Task AFindingsRoundOfAHeldFlightKeepsItsFindingsAndStartsAfterTheLand()
    {
        NodeAdvances();
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA1"), "controller")).Error.ShouldBeNull();
        PrHeadAsPushed(flight);
        var other = await Other("3");
        await Connect("TIA1", other);

        (await Run(Verbs.Review, Verbs.FlightTarget("TIA1"), Reviewer("TIA1"), "changes", "## Blocking\n- the parser drops a token")).Error.ShouldBeNull();

        Starts("TIA1").ShouldBe(1);
        Leg("TIA1").PendingRound.ShouldNotBeNull().Findings.ShouldNotBeNull().ShouldContain("drops a token");
        _state.Cards().ShouldContain(c => c.Kind == LegCommander.NodeFixRoundWaitingKind);

        await Land(other);
        await Sweep();

        Starts("TIA1").ShouldBe(2);
        _workers.Started.Last().Brief.ShouldContain("drops a token");
        _state.Cards().Count(c => c.Kind == LegCommander.NodeFixRoundKind).ShouldBe(1);
    }

    [Fact]
    public async Task ALegPutBackByAHoldForAnUnblockerLosesItsWaitingRound()
    {
        await FailedParser();
        var other = await Other("3");
        await Connect("TIA1", other);
        (await GoAround("TIA1")).Error.ShouldBeNull();

        await _legs.HoldForUnblockerAsync("TIA1/parser", other, Ct);

        Leg("TIA1").State.ShouldBe(LegState.Planned);
        Leg("TIA1").PendingRound.ShouldBeNull();
    }

    [Fact]
    public async Task TheStatusSaysTheLegGoesRoundAgainAndWhatItWaitsForNotThatItFailed()
    {
        await FailedParser();
        var other = await Other("3");
        await Connect("TIA1", other);
        (await GoAround("TIA1")).Error.ShouldBeNull();

        var row = F("TIA1");
        var legs = _state.Legs("TIA1");
        var line = FlightPlaces.Describe(row, legs, TimeZoneInfo.Utc, DateTimeOffset.UtcNow, known: _state.Flights());
        line.WaitsFor.ShouldNotBeNull().ShouldContain("leg parser goes round again");
        line.WaitsFor.ShouldContain("TIA3");
        line.WaitsFor.ShouldNotContain("failed");
        FlightPhases.Of(row, legs).ShouldNotBe(FlightPhase.Failed);
        FlightEtas.Why(row, legs, DateTimeOffset.UtcNow).ShouldNotBe("a leg failed");
        new Digest(_state, TimeProvider.System).Compose(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow).Detail.ShouldNotContain("TIA1/parser failed");
    }
}
