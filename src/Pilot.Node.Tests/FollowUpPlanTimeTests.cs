using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL401: a flight with no legs records a <c>--package</c> follow-up before it plans (the planner brief says so), is held on it, still takes its
/// leg plan while held, and flies its first leg with the package in the brief once the other flight has landed and the feed serves the version.
/// The other flight is a row seeded on this node (its making has its own tests); fakes only, no real process.
/// </summary>
public sealed class FollowUpPlanTimeTests() : LegHoldTestsBase(flightsGitHub: true)
{
    private FlightRow Filing => _state.Flights().Single(f => f.Code == "TIA1");

    [Fact]
    public async Task AFlightWithNoLegsThatRecordedAPackageFollowUpIsPlannedWhileHeldAndItsFirstLegStartsWithThePinOnceItIsUp()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        _state.Legs("TIA1").ShouldBeEmpty();
        // What the node did for the planner's `follow-up --package`: the other repo's flight made, this one connected to it and held.
        var follow = new FlightRow
        {
            Code = "COR1", Repo = "Drawboard.Core", RepoPath = Core, Issue = 5, Branch = "flight/cor1", Worktree = Path.Combine(Core, "COR1"), Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        };
        _state.PutFlight(follow);
        _state.PutFlight(Filing with
        {
            State = FlightState.Held,
            Connections = ["COR1"],
            RepoFollowUps = [new CrossRepoFollowUp { Repo = "SharpAstro/Drawboard.Core", Issue = 5, Title = "Expose the API", Package = true, Flight = "COR1", Node = "this node", At = Start }],
        });

        // The plan is taken while held, and the leg waits.
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=bump", "goal=Bump the pin and use the API", "done-when=The build passes")).Ok.ShouldBeTrue();
        L("bump").State.ShouldBe(LegState.Planned);
        Filing.State.ShouldBe(FlightState.Held);
        var started = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.Count.ShouldBe(started);

        // The other flight lands, and its package is up.
        _feed.Publish("Drawboard.Core", "1.2.5");
        _state.PutFlight(_state.Flights().Single(f => f.Code == "COR1") with { State = FlightState.Landed });
        _state.PutFlight(Filing with { PackageWaits = [new PackageWait { Id = "Drawboard.Core", Line = "1.2", Above = "1.2.5", Producer = follow.Code, Since = Start, Commit = "abc1234" }] });
        await _flights.ReleaseLandedConnectionsAsync(Ct);
        _feed.Publish("Drawboard.Core", "1.2.6");
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        _legs.Models = new RoleModels(null);
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.Count.ShouldBe(started + 1);
        Filing.State.ShouldBe(FlightState.Flying);
        Filing.PackagePins.ShouldHaveSingleItem().Version.ShouldBe("1.2.6");
        L("bump").State.ShouldBe(LegState.Flying);
        var brief = _workers.Started.Last().Brief;
        brief.ShouldContain("## Packages to take");
        brief.ShouldContain("Drawboard.Core");
    }
}
