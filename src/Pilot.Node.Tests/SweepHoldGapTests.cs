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
    public async Task TwoHoldsInARowThatLandBetweenTheSweepsAskAndStartAsyncsRingNoCouldNotStartCard()
    {
        _github.Issues[1] = "Planets";
        _flights.Trackers = new Trackers([new GitHubTracker(_github)]);
        _legs.Models = new RoleModels(new NodeSettings());
        var outage = new TurnOutage(_state);
        _legs.Gate = new StartGate(_state, _clock) { Outage = outage };
        await FlightWithTwoLegs();
        var started = _workers.Started.Count;
        var spent = 0;
        // Each sweep reads the issue twice: its own prime before the gate's ask, then the command's prime after it. The first read notes
        // a Priority write, which changes the prime key, so the command's prime reads the issue again and spends the window there.
        _github.OnPriorityRead = reads =>
        {
            if (reads % 2 == 1)
            {
                _state.NotePriorityWritten(Repo, 1);
            }
            else
            {
                spent++;
                outage.OpenLimit(_clock.GetUtcNow().AddHours(2), "the account's usage limit", _clock.GetUtcNow());
            }
        };

        await _legs.AdvanceAllAsync(Ct);
        spent.ShouldBe(1, "the first hold landed inside the gap");
        _legs.MissedOnceOf("TIA1").ShouldBeNull("a gap hold is a wait, so the step's first miss is not noted");
        _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind && c.Bin == CardBin.Ring).ShouldBeEmpty();
        // The limit lifts and the sweep tries the same step again, and the window is spent in the gap a second time. Without the wait in
        // AdvanceAsync's failure branch this second refusal of the same step would be its second miss, and ring 'could not start'.
        outage.Lift(_clock.GetUtcNow(), "tests", "the window reset").ShouldBeTrue();
        _state.NotePriorityWritten(Repo, 1);
        await _legs.AdvanceAllAsync(Ct);

        spent.ShouldBe(2, "the second hold landed inside the gap");
        _workers.Started.Count.ShouldBe(started);
        _state.Legs("TIA1").Single(l => l.Name == "parser").State.ShouldBe(LegState.Planned);
        _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind && c.Bin == CardBin.Ring).ShouldBeEmpty();
    }
}
