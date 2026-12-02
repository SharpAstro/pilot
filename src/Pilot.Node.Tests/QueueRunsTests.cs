using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #867: a merge-group run whose queue branch GitHub deleted (its group dropped or rebuilt) is cancelled by the node, once, and said on one
/// Handled line per repo; a live group's run, a run too young to judge and any run when a read fails are left alone. In-memory node, fake GitHub.
/// </summary>
public sealed class QueueRunsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly FakeGitHub _github = new();

    private PrChecks Checks() => new(_state, _github, TimeProvider.System);

    private const string Gone = "gh-readonly-queue/main/pr-1599-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Live = "gh-readonly-queue/main/pr-1600-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static MergeGroupRun Run(long id, string branch, TimeSpan age, string status = "queued") => new(id, branch, status, DateTimeOffset.UtcNow - age);

    public QueueRunsTests()
    {
        _state.PutFlight(new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "/r/plane",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 7, PullRequestUrl = "https://github.com/x/pilot/pull/7",
        });
        _github.QueueBranches = [Live];
    }

    private CardRow[] Said() => [.. _state.Cards(openOnly: false).Where(c => c.Kind == PrChecks.QueueRunsCancelled)];

    [Fact]
    public async Task ARunWhoseQueueBranchIsGoneIsCancelledOnceAndSaidOnOneHandledLine()
    {
        _github.QueueRuns =
        [
            Run(11, Gone, TimeSpan.FromMinutes(45)),
            Run(12, Gone, TimeSpan.FromMinutes(30), "in_progress"),
            Run(13, Live, TimeSpan.FromMinutes(30), "in_progress"),
            Run(14, "gh-readonly-queue/main/pr-1601-cccccccccccccccccccccccccccccccccccccccc", TimeSpan.FromSeconds(30)),
            Run(15, "main", TimeSpan.FromMinutes(30)),
        ];
        var checks = Checks();

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        // Only the runs of the deleted branch, old enough to judge: not the live group's, not one a minute old, not one on another branch.
        _github.CancelledRuns.ShouldBe([11, 12]);
        var card = Said().ShouldHaveSingleItem();
        card.Kind.ShouldBe(PrChecks.QueueRunsCancelled);
        card.Bin.ShouldBe(CardBin.Handled);
        card.Subject.ShouldBe(Verbs.RepoTarget("/r/pilot"));
        card.Title.ShouldBe("2 merge-group runs of pilot cancelled: their queue groups are gone");
        card.Detail.ShouldNotBeNull().ShouldSatisfyAllConditions(
            d => d.ShouldContain($"run 11 on {Gone} (queued since"),
            d => d.ShouldContain($"run 12 on {Gone} (in progress since"),
            d => d.ShouldNotContain("run 13"));
    }

    [Fact]
    public async Task NothingIsCancelledWhenTheBranchesOrTheRunsCannotBeRead()
    {
        _github.QueueRuns = [Run(21, Gone, TimeSpan.FromMinutes(45))];
        _github.QueueBranches = null;
        await new PrChecks(_state, _github, TimeProvider.System).LookAsync(Ct);

        _github.QueueBranches = [Live];
        _github.QueueRuns = null;
        await new PrChecks(_state, _github, TimeProvider.System).LookAsync(Ct);

        _github.CancelledRuns.ShouldBeEmpty();
        Said().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelGitHubRefusesIsNoCardAndTheOthersStillGo()
    {
        _github.QueueRuns = [Run(31, Gone, TimeSpan.FromMinutes(45)), Run(32, Gone, TimeSpan.FromMinutes(40))];
        _github.CancelRefused[31] = "Cannot cancel a workflow run that is completed.";

        await Checks().LookAsync(Ct);

        _github.CancelledRuns.ShouldBe([32]);
        Said().ShouldHaveSingleItem().Title.ShouldBe("1 merge-group run of pilot cancelled: its queue group is gone");
    }

    [Fact]
    public async Task ARepoWithNoFlightPrIsNotRead()
    {
        _state.PutFlight(_state.Flights().Single() with { PullRequest = null, PullRequestUrl = null });
        _github.QueueRuns = [Run(41, Gone, TimeSpan.FromMinutes(45))];

        await Checks().LookAsync(Ct);

        _github.CancelledRuns.ShouldBeEmpty();
    }

    [Fact]
    public void TheRunsReadAsGhPrintsThem()
    {
        var runs = MergeGroupRun.Parse($"46659476845\t{Gone}\tqueued\t2026-12-01T13:44:03Z\nnot a run\n46660381175\t{Live}\tin_progress\t2026-12-01T14:01:00Z\n");

        runs.Select(r => (r.Id, r.Branch, r.Status)).ShouldBe([(46659476845L, Gone, "queued"), (46660381175L, Live, "in_progress")]);
        runs[0].CreatedAt.ShouldBe(new DateTimeOffset(2026, 12, 1, 13, 44, 3, TimeSpan.Zero));
    }
}
