using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The sweep asks the start gate, then primes the issue and waits for the lock before StartAsync asks again (#1505): a reading that
/// lands in that gap holds the start inside StartAsync, and the sweep treats it as a wait, not as a miss that rings 'could not start'.
/// </summary>
public sealed class SweepHoldGapTests : LegCommanderTestsBase
{
    [Fact]
    public async Task AHoldThatLandsBetweenTheSweepsAskAndStartAsyncsRingsNoCouldNotStartCard()
    {
        _github.Issues[1] = "Planets";
        _flights.Trackers = new Trackers([new GitHubTracker(_github)]);
        _legs.Models = new RoleModels(new NodeSettings());
        var outage = new TurnOutage(_state);
        _legs.Gate = new StartGate(_state, _clock) { Outage = outage };
        await FlightWithTwoLegs();
        var started = _workers.Started.Count;
        var spent = false;
        // The sweep's first read comes before its gate ask; the command's own read comes after it, and spends the window there.
        _github.OnPriorityRead = _ =>
        {
            if (_github.PriorityReads >= 2 && !spent)
            {
                spent = true;
                outage.OpenLimit(_clock.GetUtcNow().AddHours(2), "the account's usage limit", _clock.GetUtcNow());
            }
        };

        await _legs.AdvanceAllAsync(Ct);

        spent.ShouldBeTrue("the hold landed inside the gap");
        _workers.Started.Count.ShouldBe(started);
        _state.Legs("TIA1").Single(l => l.Name == "parser").State.ShouldBe(LegState.Planned);
        _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind && c.Bin == CardBin.Ring).ShouldBeEmpty();
        await _legs.AdvanceAllAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);
        _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind && c.Bin == CardBin.Ring).ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == LegCommander.NextStepKind).ShouldBeLessThanOrEqualTo(1);
    }
}
