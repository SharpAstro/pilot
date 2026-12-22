using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A planner that waits on an open overlap card holds no repo (#2083): the flight it overlaps flies meanwhile, and after the answer the fresh
/// planner takes its turn. One flight per repo, on the in-memory git. TIA1 is the asking flight and the older one; its idle planner's row
/// stays listed after the node stopped it, as the tracker lists it for a poll or two.
/// </summary>
public sealed class OverlapHoldTests : LegCommanderTestsBase
{
    private const string PlannerOfOne = "du1-tia1-plan";

    private FlightRow F(string code) => _state.Flights().Single(f => f.Code == code);

    private LegRow TwosLeg(string name) => _state.Legs("TIA2").Single(l => l.Name == name);

    private async Task Started(string code) => await _legs.WhenNotStartingAsync(code, TimeSpan.FromMinutes(5), Ct);

    private async Task Sweep()
    {
        await _legs.AdvanceAllAsync(Ct);
        await Started("TIA1");
        await Started("TIA2");
    }

    /// <summary>TIA1, whose planner is idle and has asked about TIA2, which has two planned legs.</summary>
    private async Task AskedAboutTheSecond()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        foreach (var issue in new[] { "1", "2" })
        {
            (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [issue, "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        }
        foreach (var name in new[] { "one", "two" })
        {
            (await Leg(Verbs.PlanLeg, "flight/TIA2", $"name={name}", "goal=Do it", "done-when=It is done")).Error.ShouldBeNull();
        }
        _state.PutSession(new SessionRow
        {
            Id = "plan0001", SessionId = "plan0001-0000-4000-8000-000000000000", Name = PlannerOfOne, Kind = SessionKind.Background, Cwd = "/elsewhere",
            Role = SessionRole.Planner, Flight = "TIA1", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
        (await Leg(Verbs.Overlap, "flight/TIA1", "TIA2", "it edits the same parser")).Error.ShouldBeNull();
        F("TIA1").Overlaps.ShouldHaveSingleItem().Answer.ShouldBe(OverlapAnswer.Pending);
    }

    [Fact]
    public async Task TheOverlappedFlightsPlannedLegStartsOnTheSweepWhileTheAskingPlannerWaitsOnTheCard()
    {
        await AskedAboutTheSecond();

        await Sweep();

        TwosLeg("one").State.ShouldBe(LegState.Flying, $"queued: {TwosLeg("one").Queued}");
        _workers.Started.Select(w => w.Name).ShouldNotContain(PlannerOfOne);
    }

    [Fact]
    public async Task AfterPlanInParallelTheFreshPlannerWaitsBehindTheFlyingLegAndStartsOnceItIsDone()
    {
        await AskedAboutTheSecond();
        await Sweep();
        TwosLeg("one").State.ShouldBe(LegState.Flying, $"queued: {TwosLeg("one").Queued}");

        (await Leg(Verbs.Separate, "flight/TIA1", "TIA2")).Error.ShouldBeNull();

        // The stopped planner's row is still listed: it must not make TIA1 the repo's older holder.
        _state.Sessions().ShouldContain(s => s.Name == PlannerOfOne && s.State == SessionState.Idle);
        F("TIA1").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it (a leg is flying)");
        // The sweep asks again with the row still there, as a plain plan-flight: still behind the leg.
        await Sweep();
        _workers.Started.Select(w => w.Name).ShouldNotContain(PlannerOfOne);
        F("TIA1").Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it");

        _state.PutLeg(TwosLeg("one") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        await Sweep();

        _workers.Started.Select(w => w.Name).ShouldContain(PlannerOfOne);
        F("TIA1").Queued.ShouldBeNull();
    }
}
