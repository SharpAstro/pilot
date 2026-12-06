using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A leg that failed while its flight waited on a <c>--package</c> follow-up is sent round by the node, once, when that follow-up's flight has
/// landed (pilot #1718, gap 1). The node's own state, fake workers and fake GitHub, a fake clock, no real process and no wall-clock wait.
/// </summary>
public sealed class FollowUpResumeTests() : LegHoldTestsBase(flightsGitHub: true)
{
    private const string Failed = "the parser trips on a bug in Drawboard.Core";

    private FlightRow Filing => _state.Flights().Single(f => f.Code == "TIA1");

    private LegWatch Watch() => new(_state, (c, ct) => _legs.RunAsync(c, ct), _time);

    private void Recorded(bool package = true, DateTimeOffset? at = null, string? flight = "COR1") =>
        _state.PutFlight(Filing with
        {
            RepoFollowUps = [.. Filing.RepoFollowUps, new CrossRepoFollowUp
            {
                Repo = "SharpAstro/Drawboard.Core", Issue = 5, Title = "Fix the thing", Package = package, Flight = flight, Node = "this node", At = at ?? Start,
            }],
        });

    private void FollowUpFlight(FlightState flightState)
    {
        var row = new FlightRow
        {
            Code = "COR1", Repo = "Drawboard.Core", RepoPath = Core, Issue = 5, Branch = "flight/cor1", Worktree = Path.Combine(Core, "COR1"), Base = "main",
            State = flightState, CreatedAt = Start,
        };
        _state.PutFlight(row);
    }

    private async Task FailParser()
    {
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "failed", Failed)).Ok.ShouldBeTrue();
        L("parser").State.ShouldBe(LegState.Failed);
    }

    [Fact]
    public async Task AFailedLegIsSentRoundOnceWhenItsFollowUpHasLandedAndItsCardCloses()
    {
        await FlyingParser();
        FollowUpFlight(FlightState.Flying);
        Recorded();
        await FailParser();
        var rounds = L("parser").GoArounds;

        FollowUpFlight(FlightState.Landed);
        await Watch().LookAsync(Ct);

        var leg = L("parser");
        leg.GoArounds.ShouldBe(rounds + 1);
        leg.State.ShouldNotBe(LegState.Failed);
        // The leg view reads the node's restart from the leg's own go-around: the sweep's, at or after its look.
        leg.GoAroundReasons[^1].By.ShouldBe(FollowUpWait.NodeWho);
        FollowUpWait.Restarted(Filing, leg).ShouldBeTrue();
        Filing.RepoFollowUps.Single().Landed.ShouldNotBeNull();
        Filing.RepoFollowUps.Single().Resumed.ShouldNotBeNull();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == "leg-failed");
        var handled = _state.Cards().Single(c => c.Kind == LegWatch.FollowUpResumedKind);
        handled.Bin.ShouldBe(CardBin.Handled);
        handled.Title.ShouldContain("COR1 landed");
    }

    [Fact]
    public async Task AFailedLegStaysFailedWhileTheFollowUpsFlightStillFlies()
    {
        await FlyingParser();
        FollowUpFlight(FlightState.Flying);
        Recorded();
        await FailParser();

        await Watch().LookAsync(Ct);

        L("parser").State.ShouldBe(LegState.Failed);
        Filing.RepoFollowUps.Single().Landed.ShouldBeNull();
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == "leg-failed");
    }

    [Fact]
    public async Task ASecondLookAfterTheRestartDoesNotSendTheLegRoundAgain()
    {
        await FlyingParser();
        FollowUpFlight(FlightState.Flying);
        Recorded();
        await FailParser();
        FollowUpFlight(FlightState.Landed);
        var watch = Watch();
        await watch.LookAsync(Ct);
        var rounds = L("parser").GoArounds;
        // It fails again for another reason: the landing already did its restart.
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "failed", "another bug")).Ok.ShouldBeTrue();

        _time.Advance(TimeSpan.FromMinutes(5));
        await watch.LookAsync(Ct);

        L("parser").GoArounds.ShouldBe(rounds);
        L("parser").State.ShouldBe(LegState.Failed);
        _state.Cards().Count(c => c.Kind == LegWatch.FollowUpResumedKind).ShouldBe(1);
    }

    [Fact]
    public async Task ALegThatFailedBeforeTheFollowUpWasRecordedAndAFlightWithNoPackageFollowUpAreLeftAlone()
    {
        await FlyingParser();
        FollowUpFlight(FlightState.Landed);
        await FailParser();
        // Recorded after the leg failed: the failure was not on it.
        _time.Advance(TimeSpan.FromHours(1));
        Recorded(at: _time.GetUtcNow());

        await Watch().LookAsync(Ct);

        L("parser").State.ShouldBe(LegState.Failed);

        // A follow-up recorded without --package is the landing's, not a release this flight waited on.
        _state.PutFlight(Filing with { RepoFollowUps = [Filing.RepoFollowUps.Single() with { Package = false, Resumed = null, Landed = null }] });
        await Watch().LookAsync(Ct);

        L("parser").State.ShouldBe(LegState.Failed);
        Filing.RepoFollowUps.Single().Resumed.ShouldBeNull();
    }

    [Fact]
    public async Task ALegTheSweepSkippedAndAPersonSentRoundIsNotReadAsTheNodesRestart()
    {
        await FlyingParser();
        FollowUpFlight(FlightState.Landed);
        await FailParser();
        // Recorded after the leg failed: the sweep looks and stamps the row, and sends nothing.
        _time.Advance(TimeSpan.FromHours(1));
        Recorded(at: _time.GetUtcNow());
        var rounds = L("parser").GoArounds;
        await Watch().LookAsync(Ct);
        Filing.RepoFollowUps.Single().Resumed.ShouldNotBeNull();
        L("parser").GoArounds.ShouldBe(rounds);

        // A person sends it round by hand after the look.
        _time.Advance(TimeSpan.FromMinutes(1));
        (await Leg(Verbs.GoAround, "flight/TIA1/parser", "try it again")).Ok.ShouldBeTrue();

        var leg = L("parser");
        leg.GoArounds.ShouldBe(rounds + 1);
        leg.State.ShouldNotBe(LegState.Failed);
        FollowUpWait.Restarted(Filing, leg).ShouldBeFalse();
        _state.Cards().ShouldNotContain(c => c.Kind == LegWatch.FollowUpResumedKind);
    }
}
