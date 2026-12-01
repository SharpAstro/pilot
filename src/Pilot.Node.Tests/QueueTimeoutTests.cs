using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #867: a PR GitHub's merge queue drops for its check timeout (no check failed: the group's run waited for a runner, as #1599's did for 45 minutes)
/// is queued again by the node once at that head, said on a Handled line; a second timeout drop at the same head rings, and is not queued again. A drop
/// for a failed check is as before. In-memory node, fake GitHub.
/// </summary>
public sealed class QueueTimeoutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly FakeGitHub _github = new();

    private PrChecks Checks() => new(_state, _github, TimeProvider.System);

    private static string Head(char c) => new(c, 40);

    private void Flight(string code, int pr)
    {
        _state.PutFlight(new FlightRow
        {
            Code = code, Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = "/r/plane",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = pr, PullRequestUrl = $"https://github.com/x/tianwen/pull/{pr}",
        });
        _state.PutLeg(new LegRow { Flight = code, Name = "a", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
    }

    private void Dropped(string head, DateTimeOffset at, string reason = "CHECKS_TIMED_OUT") =>
        _github.Queue = GhAnswers.MergeQueue("dropped", head, removedAt: at, removedReason: reason);

    [Fact]
    public async Task AFirstTimeoutDropIsQueuedAgainOnceWithAHandledLine()
    {
        Flight("TIA81", 81);
        Dropped(Head('a'), DateTimeOffset.UtcNow.AddMinutes(-1));

        await Checks().LookAsync(Ct);
        await Checks().LookAsync(Ct);

        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(81);
        var line = _state.Cards().Where(c => c.Kind == PrChecks.QueueTimeoutRequeuedKind).ShouldHaveSingleItem();
        line.Bin.ShouldBe(CardBin.Handled);
        line.Detail.ShouldNotBeNull().ShouldContain("no check failed");
        _state.Cards().ShouldNotContain(c => c.Kind == PrChecks.QueueDropped && c.State == CardState.Open);
    }

    [Fact]
    public async Task ASecondTimeoutDropAtTheSameHeadRingsAndIsNotQueuedAgain()
    {
        Flight("TIA82", 82);
        Dropped(Head('b'), DateTimeOffset.UtcNow.AddMinutes(-30));
        await Checks().LookAsync(Ct);
        _github.Merged.Count.ShouldBe(1);

        Dropped(Head('b'), DateTimeOffset.UtcNow.AddMinutes(-1));
        await Checks().LookAsync(Ct);
        await Checks().LookAsync(Ct);

        _github.Merged.Count.ShouldBe(1);
        var ring = _state.Cards().Where(c => c.Kind == PrChecks.QueueDropped && c.State == CardState.Open).ShouldHaveSingleItem();
        ring.Bin.ShouldBe(CardBin.ForYou);
        ring.Title.ShouldContain("check timeout a second time");
    }

    [Fact]
    public async Task ATimeoutDropAtANewHeadIsQueuedAgainOnceMore()
    {
        Flight("TIA83", 83);
        Dropped(Head('c'), DateTimeOffset.UtcNow.AddMinutes(-30));
        await Checks().LookAsync(Ct);

        Dropped(Head('d'), DateTimeOffset.UtcNow.AddMinutes(-1));
        await Checks().LookAsync(Ct);

        _github.Merged.Count.ShouldBe(2);
        _state.Cards().ShouldNotContain(c => c.Kind == PrChecks.QueueDropped && c.State == CardState.Open);
    }

    [Theory]
    [InlineData("CHECKS_TIMED_OUT", true)]
    [InlineData("checks timed out", true)]
    [InlineData("FAILED_CHECKS", false)]
    [InlineData("MERGE_CONFLICT", false)]
    [InlineData(null, false)]
    public void ATimeoutIsToldFromAFailedCheckOrAConflict(string? reason, bool timeout) => PrChecks.IsCheckTimeout(reason).ShouldBe(timeout);
}
