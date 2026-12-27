using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2211: the branches line is said again only when it changes, across a restart too. A landed flight whose repo folder is gone is kept
/// before any git runs, so no test here starts a process.
/// </summary>
public sealed class LandedBranchSummaryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);
    private const string Line = "branches: deleted 0, kept 1: 1 repo-gone";

    private readonly ManualTime _time = new(Start);
    private readonly InMemoryJournal _journal = new();
    private readonly string _gone = Path.Combine(Path.GetTempPath(), "p2lbsum-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeState Node() => new(_journal, _time);

    private void Land(NodeState state, string code) => state.PutFlight(new FlightRow
    {
        Code = code, Repo = "repo", RepoPath = _gone, Issue = 1, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = Path.Combine(_gone, code),
        Base = "origin/main", State = FlightState.Landed, CreatedAt = Start.AddDays(-30), LandedAt = Start.AddDays(-20), ReviewRounds = [],
    });

    private async Task Sweep(NodeState state)
    {
        _time.Advance(TimeSpan.FromMinutes(10));
        await new LandedBranchSweep(state, new LandedBranches(new GitCli()), github: null, _time).SweepAsync(Ct);
    }

    private static string[] Lines(NodeState state) =>
        [.. state.Cards().Where(c => c.Kind == LandedBranchSweep.SummaryKind).OrderBy(c => c.At).Select(c => c.Title)];

    [Fact]
    public async Task ASecondSweeperOnTheSameStateSaysNothingAgain()
    {
        var state = Node();
        Land(state, "PIL1");

        await Sweep(state);
        await Sweep(state);

        Lines(state).ShouldBe([Line]);
    }

    [Fact]
    public async Task ARestartSaysNothingAgain()
    {
        var before = Node();
        Land(before, "PIL1");
        await Sweep(before);

        var after = Node();
        await Sweep(after);

        Lines(after).ShouldBe([Line]);
    }

    [Fact]
    public async Task AChangedCountAfterARestartIsSaid()
    {
        var before = Node();
        Land(before, "PIL1");
        await Sweep(before);

        var after = Node();
        Land(after, "PIL2");
        await Sweep(after);
        await Sweep(after);

        Lines(after).ShouldBe([Line, "branches: deleted 0, kept 2: 2 repo-gone"]);
    }
}
