using System.Diagnostics;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #826: `pilot flight move DIR176` waited on the commander's lock behind a command that held it, answered "queued ... still running
/// after 90 s", and 30 min later nothing had moved and nothing said why. A move that is not to happen yet (a leg flying, a review reading)
/// is refused at once, before the lock is waited for, with the reason.
/// </summary>
public sealed class MoveRefusalTests : LegCommanderTestsBase
{
    [Fact]
    public async Task AMoveOfAFlightWithALegFlyingIsRefusedAtOnceWhileTheLockIsHeld()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Flying, StartedAt = DateTimeOffset.UtcNow });
        await _legs.Lock.WaitAsync(Verbs.Merge, "flight/TIA1", Ct);
        try
        {
            var clock = Stopwatch.StartNew();

            var refused = await Leg(Verbs.MoveFlight, "flight/TIA1");

            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2), "refused without waiting for the lock");
            refused.Ok.ShouldBeFalse();
            refused.Waiting.ShouldBeNull();
            refused.Error.ShouldNotBeNull().ShouldContain("TIA1/parser is flying: a flight moves once its leg has finished");
        }
        finally
        {
            _legs.Lock.Release();
        }
    }
}
