using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A review's notes whose review-notes leg GitHub's pause kept from being planned or started ring nobody while the pause holds (PIL1438,
/// PIL1406's c32402 and c32454): the plan is told apart from "no leg could be planned", the hold's next look past the pause end plans the leg,
/// and a planned leg whose start waits out the pause is no holding-timeout card. A refusal for another reason still rings notes-unmade.
/// In memory, timed PrChecks looks on the commander's shifted clock, no process.
/// </summary>
public sealed class GitHubPauseNotesTests : ReviewTestsBase
{
    private const string Notes = "Checked.\n\n## Not blocking\n- rename `x` to `count`";

    private readonly GhBudget _budget;

    public GitHubPauseNotesTests()
    {
        NodeAdvances();
        _budget = new GhBudget(_clock);
        _legs.GhBudget = _budget;
    }

    private PrChecks TimedChecks() => new(_state, _github, _clock, _flights, _legs) { WatchtowerLive = () => true };

    private int ArmedReads() => _github.Reads.Where(r => r.Key.Call == nameof(IGitHub.AutoMergeArmedAsync)).Sum(r => r.Value);

    private bool NotesLegPlanned(string code) => _state.Legs(code).Any(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal));

    private async Task<FlightRow> OpenPr(string issue)
    {
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        return flight;
    }

    private async Task Pass(FlightRow flight) =>
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Notes)).Error.ShouldBeNull();

    [Fact]
    public async Task APlanMetByThePauseRingsNothingIsNotAskedAgainBeforeTheEndAndIsMadeAtTheFirstLookPastIt()
    {
        // The budget is free, so the take-back reads and disarms; the disarm meets GitHub's limit. Only the hold's own pause clock keeps the
        // plan from being asked again (a held budget would refuse before any call and could not tell the two apart).
        var flight = await OpenPr("501");
        _github.AutoMergeArmed.Enqueue((F(flight.Code).PullRequest.ShouldNotBeNull(), "cafe0000aaaabbbbccccdddd", "squash"));
        var until = _clock.GetUtcNow().AddMinutes(25);
        _github.DisarmFailure = new RateLimitedException("gh could not turn auto-merge off: API rate limit exceeded", until);
        _budget.HeldUntil().ShouldBeNull();

        await Pass(flight);

        NotesLegPlanned(flight.Code).ShouldBeFalse();
        F(flight.Code).Holding.ShouldNotBeNull().By.ShouldBe("node");
        Open().ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
        _legs.GitHubPauseOf(flight.Code).ShouldBe(until);
        var cardsBefore = Open().Where(c => c.Bin == CardBin.Ring).Select(c => c.Id).ToList();
        var reads = ArmedReads();
        var disarms = _github.DisarmAttempts;
        reads.ShouldBeGreaterThan(0);
        disarms.ShouldBeGreaterThan(0);

        // Looked at again before the end: the plan is not asked (no armed read, no disarm), nothing rings.
        var checks = TimedChecks();
        await checks.LookAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await checks.LookAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(14));
        await checks.LookAsync(Ct);

        ArmedReads().ShouldBe(reads);
        _github.DisarmAttempts.ShouldBe(disarms);
        NotesLegPlanned(flight.Code).ShouldBeFalse();
        F(flight.Code).Holding.ShouldNotBeNull().By.ShouldBe("node");
        Open().ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
        Open().Where(c => c.Bin == CardBin.Ring).Select(c => c.Id).ShouldBe(cardsBefore);

        // GitHub answers again and the pause is over: the first look plans the leg and the hold waits on it.
        _github.DisarmFailure = null;
        _clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);

        _github.DisarmAttempts.ShouldBeGreaterThan(disarms);
        NotesLegPlanned(flight.Code).ShouldBeTrue();
        F(flight.Code).Holding.ShouldNotBeNull().By.ShouldBe(LegCommander.ReviewNotesLeg);
        Open().ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    public async Task APlannedLegWhoseStartWaitsOutThePauseRingsNoTimeoutBeforeTheEndNorWithinTheBoundAfterItAndRingsOnceItStillHasNotStarted()
    {
        var flight = await OpenPr("502");
        await Pass(flight);
        NotesLegPlanned(flight.Code).ShouldBeTrue();
        var checks = TimedChecks();
        var bound = checks.HoldingBound;
        var since = F(flight.Code).Holding.ShouldNotBeNull().Since;

        // The sweep's start of the leg meets the pause, which ends well past Since plus the bound.
        _github.ArmedUnknown = true;
        var until = _clock.GetUtcNow() + bound + TimeSpan.FromMinutes(10);
        _budget.Refused(until);
        await _legs.AdvanceAllAsync(Ct);
        _legs.GitHubPauseOf(flight.Code).ShouldBe(until);
        _state.Legs(flight.Code).Single(l => l.Name == LegCommander.ReviewNotesLeg).State.ShouldBe(LegState.Planned);

        _clock.Advance(bound + TimeSpan.FromMinutes(5));
        (_clock.GetUtcNow() - since).ShouldBeGreaterThan(bound);
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // Past the end, within the bound after it: still nothing.
        _clock.Advance((until + bound - TimeSpan.FromMinutes(1)) - _clock.GetUtcNow());
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == LegCommander.HoldingTimeoutKind);

        // A bound past the end the leg has still not started: planned and never started, as ever.
        _clock.Advance((until + bound + TimeSpan.FromMinutes(1)) - _clock.GetUtcNow());
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);
        var card = Open().Single(c => c.Kind == LegCommander.HoldingTimeoutKind);
        card.Summary.ShouldNotBeNull().ShouldContain("was planned and never started");
    }

    [Fact]
    public async Task APlanRefusedForAnotherReasonStillRingsNotesUnmade()
    {
        var flight = await OpenPr("503");
        // GitHub answers (no pause), but the merge is armed and will not be taken back: refused, and not as the pause.
        _github.AutoMergeArmed.Enqueue((F(flight.Code).PullRequest.ShouldNotBeNull(), "cafe0000aaaabbbbccccdddd", "squash"));
        _github.DisarmFails = "no way";

        await Pass(flight);
        await TimedChecks().LookAsync(Ct);

        NotesLegPlanned(flight.Code).ShouldBeFalse();
        _legs.GitHubPauseOf(flight.Code).ShouldBeNull();
        Open().ShouldContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }
}
