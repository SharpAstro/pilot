using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The start gate's pace projection across a node restart (#1459): the first sweep after it holds a start the climb says would overrun the window.</summary>
public sealed class RestartPaceSweepTests : LegCommanderTestsBase
{
    [Fact]
    public async Task TheFirstSweepAfterARestartHoldsOnThePaceItReadBefore()
    {
        var now = DateTimeOffset.UtcNow;
        var resets = now.AddHours(1);
        var path = FiveHourReadingsFile.FileIn(Path.Combine(_root, "readings"));

        // The node before the restart reads a climb of 72, 75 and 78 % five minutes apart.
        var before = new NodeState(new InMemoryJournal(), TimeProvider.System);
        before.KeepReadingsIn(new FiveHourReadingsFile(path));
        var used = new[] { 72.0, 75.0, 78.0 };
        for (var i = 0; i < used.Length; i++)
        {
            before.PutUsage(new UsageRow
            {
                ReadAt = now - TimeSpan.FromMinutes(5 * (used.Length - 1 - i)) - TimeSpan.FromSeconds(10),
                FiveHour = new UsageWindow { UsedPercent = used[i], ResetsAt = resets },
            });
        }

        // The restarted node (_state) has the figure the journal restored, then seeds its readings.
        _state.PutUsage(new UsageRow { ReadAt = now - TimeSpan.FromSeconds(10), FiveHour = new UsageWindow { UsedPercent = 78, ResetsAt = resets } });
        _state.KeepReadingsIn(new FiveHourReadingsFile(path));

        await FlightWithTwoLegs();
        _legs.Models = new RoleModels(null);
        await _legs.AdvanceAllAsync(Ct);

        _workers.Started.ShouldBeEmpty();
        var waits = _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind).ToArray();
        waits.ShouldNotBeEmpty();
        waits.ShouldAllBe(c => c.Bin == CardBin.Handled);
        waits.ShouldContain(c => c.Title.Contains("heading for", StringComparison.Ordinal));
    }
}
