using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A repo's open-issue priorities are read once and kept for a span, dropped by a priority set, and never kept from a failed read (#1403). In memory.</summary>
public sealed class PriorityReadCacheTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 27, 20, 46, 0, TimeSpan.Zero);
    private static readonly TimeSpan Span = TimeSpan.FromSeconds(90);

    private sealed class Reader(bool whole = true)
    {
        public int Calls { get; private set; }

        public Action? During { get; init; }

        public Task<(Dictionary<int, IssuePriority> Levels, bool Whole)> Read()
        {
            Calls++;
            During?.Invoke();
            return Task.FromResult((new Dictionary<int, IssuePriority> { [1] = IssuePriority.High }, whole));
        }
    }

    [Fact]
    public async Task AReadInsideTheSpanIsServedFromTheKeptOneAndOneAfterItReadsAgain()
    {
        var cache = new PriorityReadCache(Span);
        var reader = new Reader();

        await cache.GetAsync("r", T0, reader.Read);
        (await cache.GetAsync("r", T0 + Span - TimeSpan.FromSeconds(1), reader.Read))[1].ShouldBe(IssuePriority.High);
        reader.Calls.ShouldBe(1);

        await cache.GetAsync("r", T0 + Span, reader.Read);
        reader.Calls.ShouldBe(2);
        await cache.GetAsync("other", T0, reader.Read);
        reader.Calls.ShouldBe(3, "another repo has its own read");
    }

    /// <summary>
    /// The node's own cache (GhCli.Priorities) carries PriorityFresh, and a read serves three repo watch passes (#1503) where a pass is the
    /// watch's Interval plus the pass's duration (it sleeps after the pass), here 100 s (under the two minutes the slack holds for): the third pass still reads from the first.
    /// </summary>
    [Fact]
    public async Task TheNodesReadServesThreeRepoWatchPasses()
    {
        GhCli.Priorities.Fresh.ShouldBe(GhCli.PriorityFresh);
        var cache = new PriorityReadCache(GhCli.Priorities.Fresh);
        var reader = new Reader();
        var period = RepoWatch.DefaultInterval + TimeSpan.FromSeconds(100);

        for (var pass = 0; pass < 3; pass++)
        {
            await cache.GetAsync("r", T0 + period * pass, reader.Read);
            await cache.GetAsync("r", T0 + period * pass + TimeSpan.FromSeconds(20), reader.Read);
        }
        reader.Calls.ShouldBe(1);
        await cache.GetAsync("r", T0 + period * 3, reader.Read);
        reader.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task APrioritySetDropsTheKeptReadSoTheNextAskReads()
    {
        var cache = new PriorityReadCache(Span);
        var reader = new Reader();
        await cache.GetAsync("r", T0, reader.Read);

        cache.Drop("r");
        await cache.GetAsync("r", T0, reader.Read);

        reader.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task AReadThatWasNotWholeIsNotKeptAndOneThatBeganBeforeADropIsNotKept()
    {
        var cache = new PriorityReadCache(Span);
        var failed = new Reader(whole: false);
        await cache.GetAsync("r", T0, failed.Read);
        await cache.GetAsync("r", T0, failed.Read);
        failed.Calls.ShouldBe(2, "a failed read is asked again");

        var raced = new Reader { During = () => cache.Drop("r") };
        await cache.GetAsync("r", T0, raced.Read);
        await cache.GetAsync("r", T0, raced.Read);
        raced.Calls.ShouldBe(2, "a priority set while the read ran leaves its answer unkept");
    }
}
