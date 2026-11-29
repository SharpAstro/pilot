using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// GitHub's own remaining is read once per window, beside the node's estimate (#1403): the window line shows what GitHub says is left and what
/// it counted spent by every spender against the node's own points. Fake clock and fake reader: no process, no wait.
/// </summary>
public sealed class GhRemainingTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DateTimeOffset T0 = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = new(2026, 11, 23, 11, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig
    {
        public Rig()
        {
            Clock = new Clock(T0.AddMinutes(1));
            Counter = new GhCallCounter(Clock);
            Budget = new GhBudget(Clock);
            Log = new GhCallLog(Counter, Lines.Add, Clock, _ => Task.FromResult(Reader?.Invoke(Budget) ?? false), Budget);
        }

        public static DateTimeOffset NextEdge(DateTimeOffset now) => new DateTimeOffset((now.UtcTicks / GhCallCounter.Window.Ticks + 1) * GhCallCounter.Window.Ticks, TimeSpan.Zero).AddSeconds(1);

        public Clock Clock { get; }
        public GhCallCounter Counter { get; }
        public GhBudget Budget { get; }
        public GhCallLog Log { get; }
        public List<string> Lines { get; } = [];

        /// <summary>What the fake rate-limit reader does: writes a reading into the budget and says whether GitHub answered; null reads nothing.</summary>
        public Func<GhBudget, bool>? Reader { get; set; }

        /// <summary>The node counts <paramref name="calls"/> pr views in the window that ends at the next edge, then that edge is read.</summary>
        public async Task Edge(int calls, Func<GhBudget, bool>? reader)
        {
            for (var i = 0; i < calls; i++)
            {
                Counter.Record(["pr", "view"], "PrChecks.LookAsync");
            }
            Clock.Now = NextEdge(Clock.Now);
            Reader = reader;
            await Log.RollOnceAsync(Ct);
        }
    }

    private static Func<GhBudget, bool> Says(int remaining, DateTimeOffset reset) => budget =>
    {
        budget.Observe(remaining, 5000, reset);
        return true;
    };

    [Fact]
    public async Task TheWindowLineShowsWhatGitHubSaysIsLeft()
    {
        var rig = new Rig();
        // The first edge has only itself to say: no spent figure with no earlier reading.
        await rig.Edge(1, Says(4000, Reset));

        rig.Lines.ShouldHaveSingleItem().ShouldEndWith("GitHub: 4000/5000 left, reset 11:00Z");
    }

    [Fact]
    public async Task TheSpentFigureIsTheDropAcrossTheWindowBesideTheNodesOwnPoints()
    {
        var rig = new Rig();
        await rig.Edge(0, Says(4000, Reset));
        rig.Lines.Clear();

        await rig.Edge(3, Says(3900, Reset));

        // GitHub counted 100 points, the node knows of 3 (estimated): the rest is the sessions, workers and the owner's own gh.
        rig.Lines.ShouldHaveSingleItem().ShouldEndWith("GitHub: 3900/5000 left, reset 11:00Z; GitHub counted 100 spent, node 3");
    }

    [Fact]
    public async Task AResetInsideTheWindowIsSaidAndNoSpentFigureIsGuessed()
    {
        var rig = new Rig();
        await rig.Edge(0, Says(200, Reset));
        rig.Lines.Clear();

        await rig.Edge(2, Says(4990, Reset.AddHours(1)));

        var line = rig.Lines.ShouldHaveSingleItem();
        line.ShouldContain("a GitHub reset fell inside the window");
        line.ShouldNotContain("counted");
    }

    [Fact]
    public async Task AnUnreadableGitHubIsSaidInTheLineAndTheWindowStillRolls()
    {
        var rig = new Rig();
        await rig.Edge(1, _ => false);

        var line = rig.Lines.ShouldHaveSingleItem();
        line.ShouldStartWith("gh calls 2026-11-23 10:00Z (15 min): 1 calls");
        line.ShouldEndWith("GitHub: could not be read");
    }

    [Fact]
    public async Task AReaderThatThrowsSaysSoAndTheWindowStillRolls()
    {
        var clock = new Clock(T0.AddMinutes(1));
        var counter = new GhCallCounter(clock);
        var lines = new List<string>();
        var log = new GhCallLog(counter, lines.Add, clock, _ => throw new InvalidOperationException("gh timed out"), new GhBudget(clock));
        counter.Record(["pr", "view"], "PrChecks.LookAsync");
        clock.Now = T0.AddMinutes(15).AddSeconds(1);

        await log.RollOnceAsync(Ct);

        lines.ShouldHaveSingleItem().ShouldEndWith("GitHub: could not be read");
    }

    [Fact]
    public void ThePilotStatusGhLineJoinsTheWindowCountAndWhatGitHubSaysAndIsNullWithNeither()
    {
        // NodeInfo.GhCalls as a client reads it: built by the same helper the status route calls, on a traffic of its own clock.
        var clock = new Clock(T0.AddMinutes(1));
        var traffic = new NodeTraffic { Time = clock };
        NodeApp.GhStatusLine(traffic).ShouldBeNull("nothing counted, nothing read");

        traffic.GhBudget.Observe(4321, null, Reset);
        NodeApp.GhStatusLine(traffic).ShouldBe("GitHub says 4321 GraphQL points left, resets 11:00Z");

        traffic.GhCalls.Record(["pr", "view"], "PrChecks.LookAsync");
        clock.Now = Rig.NextEdge(clock.Now);
        var line = NodeApp.GhStatusLine(traffic).ShouldNotBeNull();
        line.ShouldStartWith("gh, last 15 min: 1 calls, ~1 points; pr view x1 (PrChecks.LookAsync)");
        line.ShouldEndWith("; GitHub says 4321 GraphQL points left, resets 11:00Z");
    }

    [Fact]
    public void AQueryThatReportsRateLimitUpdatesTheReadingTheStatusLineShows()
    {
        var rig = new Rig();
        // OpenPullRequestsInAsync parses rateLimit { remaining resetAt } and tells the budget, so the status line has it with no read.
        rig.Budget.Observe(4321, null, Reset);

        rig.Budget.Line().ShouldBe("GitHub says 4321 GraphQL points left, resets 11:00Z");
        rig.Budget.Current.Remaining.ShouldBe(4321);
        rig.Clock.Now = T0.AddMinutes(30);
        rig.Budget.Observe(4000, 5000, Reset);
        rig.Budget.Line().ShouldStartWith("GitHub says 4000/5000 GraphQL points left");
    }

    [Fact]
    public async Task AWindowTheNodeCountedNothingInStillSaysWhatGitHubCounted()
    {
        var rig = new Rig();
        await rig.Edge(0, Says(4000, Reset));
        rig.Lines.Clear();

        await rig.Edge(0, Says(3800, Reset));

        rig.Lines.ShouldHaveSingleItem().ShouldBe("gh calls (15 min): 0 calls; GitHub: 3800/5000 left, reset 11:00Z; GitHub counted 200 spent, node 0");
    }
}
