using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;
using static Pilot.Node.Tests.GhBatchFixtures;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1293: the batch read of a repo's open PRs (<see cref="GhCli.ParseOpenByHead"/>) is what every flight-PR read of a look is answered from,
/// so for one PR it must say what the single reads (<c>gh pr view</c>, <c>gh pr checks</c>, the queue's GraphQL) say of it. Each case is one PR as
/// <see cref="GhCli.OpenPullRequestsByHeadQuery"/> answers it, with the same PR's single-read JSON beside it; the two paths give the same
/// <see cref="PullRequest"/>, <see cref="MergeState"/>, <see cref="ChecksSummary"/>, auto-merge flag and <see cref="MergeQueueState"/>.
/// </summary>
public sealed class GhBatchParseTests
{
    public static TheoryData<string, string?> Cases => new()
    {
        { "pending", MergeKinds.Pending },
        { "red", MergeKinds.Blocked },
        { "conflicting", MergeKinds.Conflicts },
        { "behind", MergeKinds.Behind },
        { "draft", MergeKinds.Blocked },
        { "armed", MergeKinds.Armed },
        { "queued", MergeKinds.Queued },
        { "dropped", MergeKinds.Ready },
        { "noqueue", MergeKinds.Ready },
        { "unknown", null },
    };

    private static Scenario Of(string name) => name switch
    {
        "pending" => new Scenario(MergeStatus: "BLOCKED", Checks: [Passed(), Running()], Labels: ["pilot: recheck"]),
        "red" => new Scenario(MergeStatus: "BLOCKED", Checks: [Red(), Running()]),
        "conflicting" => new Scenario(Merge: "CONFLICTING", MergeStatus: "DIRTY", Checks: [Passed()]),
        "behind" => new Scenario(MergeStatus: "BEHIND", Checks: [Passed()]),
        "draft" => new Scenario(Draft: true, MergeStatus: "DRAFT", Checks: [Passed()]),
        "armed" => new Scenario(Armed: true, MergeStatus: "BLOCKED", Checks: [Passed(), Running()]),
        "queued" => new Scenario(InQueue: true, Position: 2, Checks: [Passed()]),
        "dropped" => new Scenario(Removed: "2026-11-23T09:30:00Z", RemovedReason: "CI_FAILURE", Checks: [Passed()]),
        "noqueue" => new Scenario(QueueEnabled: false, Checks: [Passed()]),
        "unknown" => new Scenario(MergeStatus: "UNKNOWN", Checks: [Passed()]),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheBatchAnswerSaysWhatTheSingleReadsSayOfTheSamePr(string name, string? kind)
    {
        var s = Of(name);
        var batch = One(s);

        var pull = GhCli.ParsePullRequestByBranch(ViewPullRequest(s));
        (batch.Pull.Number, batch.Pull.State, batch.Pull.Head, batch.Pull.Url, batch.Pull.Mergeable, batch.Pull.Draft).ShouldBe((pull.Number, pull.State, pull.Head, pull.Url, pull.Mergeable, pull.Draft));
        (batch.Pull.Labels ?? []).ShouldBe(pull.Labels ?? []);
        batch.HeadBranch.ShouldBe("flight/x");
        (batch.Pull.Fork, batch.Pull.HeadRef).ShouldBe((pull.Fork, "flight/x"));

        var queue = GhCli.ParseMergeQueue(QueueAnswer(s));
        batch.Queue.ShouldBe(queue);
        var merge = GhCli.ParseMergeState(ViewMergeState(s), queue);
        batch.Merge.ShouldBe(merge);
        batch.Merge?.Kind.ShouldBe(kind);
        (batch.Merge is null).ShouldBe(kind is null);

        batch.Checks.ShouldBe(s.Checks is null ? null : GhCli.ParseChecks(ViewChecks(s)));
        ((bool?)batch.AutoMergeArmed).ShouldBe(GhCli.ParseAutoMergeArmed(ViewMergeState(s)));
    }

    [Fact]
    public void TheShapesOfTheCasesAreWhatTheirNamesSay()
    {
        One(Of("pending")).Checks.ShouldNotBeNull().Status.ShouldBe(ChoiceStatus.Pending);
        One(Of("pending")).Pull.Labels.ShouldBe(["pilot: recheck"]);
        One(Of("red")).Checks.ShouldNotBeNull().Status.ShouldBe(ChoiceStatus.Failing);
        One(Of("red")).Merge.ShouldNotBeNull().FailedName.ShouldBe("build");
        One(Of("draft")).Pull.Draft.ShouldBeTrue();
        One(Of("armed")).AutoMergeArmed.ShouldBeTrue();
        One(Of("queued")).Queue.ShouldNotBeNull().Position.ShouldBe(2);
        One(Of("dropped")).Queue.ShouldNotBeNull().Queued.ShouldBeFalse();
        One(Of("dropped")).Merge.ShouldNotBeNull().DroppedFromQueue.ShouldNotBeNull();
        One(Of("noqueue")).Queue.ShouldBeNull();
        One(Of("pending")).AutoMergeArmed.ShouldBeFalse();
    }

    [Fact]
    public void ARunningCheckGivesTheStartOfTheOldestAndACompletedOneTheLongestRunLength()
    {
        var running = One(Of("pending"));
        running.CiStartedAt.ShouldBe(DateTimeOffset.Parse(Started, System.Globalization.CultureInfo.InvariantCulture));
        running.CiRunLength.ShouldBeNull("a check still runs: no length yet");

        var done = One(Of("noqueue"));
        done.CiStartedAt.ShouldBeNull();
        done.CiRunLength.ShouldBe(TimeSpan.FromMinutes(3));
    }

    // pilot #1299: the batch carries canBeRebased and the base, so a look reads a rebase-only PR as the single reads do; it counts only on a base that merges by rebase.
    [Fact]
    public void TheBatchCarriesCanBeRebasedAndItCountsOnlyOnABaseThatMergesByRebase()
    {
        var json = Batch(new Scenario(Checks: [Passed()], CanBeRebased: false));
        GhCli.NotRebaseableBases(json).ShouldBe(["main"]);
        GhCli.NotRebaseableBases(Batch(new Scenario(Checks: [Passed()], CanBeRebased: true))).ShouldBeEmpty();
        GhCli.NotRebaseableBases(Batch(new Scenario(Merge: "CONFLICTING", MergeStatus: "DIRTY", CanBeRebased: false))).ShouldBeEmpty("a real conflict is not asked about");

        var rebasing = GhCli.ParseOpenByHead(json, baseRef => baseRef == "main").PullRequests.ShouldNotBeNull().ShouldHaveSingleItem();
        rebasing.Pull.Base.ShouldBe("main");
        rebasing.Pull.Rebaseable.ShouldBe(false);
        rebasing.Merge.ShouldNotBeNull().Kind.ShouldBe(MergeKinds.RebaseOnly);

        var squashing = GhCli.ParseOpenByHead(json, _ => false).PullRequests.ShouldNotBeNull().ShouldHaveSingleItem();
        squashing.Pull.Rebaseable.ShouldBeNull("a squash-only base never reads rebase only");
        squashing.Merge.ShouldNotBeNull().Kind.ShouldBe(MergeKinds.Ready);
        GhCli.ParseOpenByHead(json).PullRequests.ShouldNotBeNull().ShouldHaveSingleItem().Pull.Rebaseable.ShouldBeNull();
    }

    [Fact]
    public void ANullOrGarbledAnswerIsNullAndTheCostIsRead()
    {
        GhCli.ParseOpenByHead("not json").PullRequests.ShouldBeNull();
        GhCli.ParseOpenByHead("{}").PullRequests.ShouldBeNull();
        GhCli.ParseOpenByHead("{\"data\":{\"repository\":null}}").PullRequests.ShouldBeNull();
        GhCli.ParseOpenByHead("{\"data\":{\"repository\":{\"pullRequests\":{\"nodes\":[\"x\",{\"number\":\"no\"}]}}}}").PullRequests.ShouldBeEmpty();

        var answer = GhCli.ParseOpenByHead(Batch(Of("pending"), cost: 5));
        answer.Cost.ShouldBe(5);
        answer.PullRequests.ShouldHaveSingleItem();
        GhCli.ParseOpenByHead("{\"data\":{\"repository\":{\"pullRequests\":{\"nodes\":[]}}}}").Cost.ShouldBe(0);
    }

    [Fact]
    public void ANodeWithNoChecksHasNullChecksAndALabelBeyondTwentyIsKept()
    {
        var many = Enumerable.Range(1, 30).Select(i => $"l{i}").Append("pilot: hold").ToArray();
        var s = new Scenario(Checks: null, Labels: many);
        var one = One(s);
        one.Checks.ShouldBeNull();
        one.Pull.Labels.ShouldNotBeNull().ShouldContain("pilot: hold");
        GhCli.OpenPullRequestsByHeadQuery.ShouldContain("labels(first:100)");
    }

    // A fork names its branches as it likes: its PR is told apart, and is the PR of no branch of the repo.
    [Fact]
    public void AForksPrIsToldApartAndIsOfNoBranchOfTheRepo()
    {
        var own = One(new Scenario(Checks: [Passed()]));
        own.Pull.Fork.ShouldBeFalse();
        own.IsOf("flight/x").ShouldBeTrue();
        own.IsOf("flight/X").ShouldBeFalse();

        var fork = new Scenario(Checks: [Passed()], Fork: true);
        One(fork).Pull.Fork.ShouldBeTrue();
        One(fork).HeadBranch.ShouldBe("flight/x");
        One(fork).IsOf("flight/x").ShouldBeFalse();
        GhCli.ParsePullRequestByBranch(ViewPullRequest(fork)).Fork.ShouldBeTrue();
    }

    [Fact]
    public void AMergedPrOfAForkCameFromNoBranchOfTheRepo()
    {
        var merged = GhCli.ParseMergedPullRequests("""[{"headRefName":"flight/x","headRefOid":"abc123","isCrossRepository":true,"number":8},{"headRefName":"flight/x","headRefOid":"def456","isCrossRepository":false,"number":7}]""");

        merged.ShouldHaveSingleItem().Number.ShouldBe(7);
    }

    [Fact]
    public void TheBatchQueryAsksEachFieldAsItsOwnToken()
    {
        // "canBeRebasedlabels(...)" once slipped past a substring check, and GitHub refused the whole batch: pin the fields as tokens.
        var tokens = GhCli.OpenPullRequestsByHeadQuery.Split([' ', '{', '}'], StringSplitOptions.RemoveEmptyEntries);
        tokens.ShouldContain("baseRefName");
        tokens.ShouldContain("canBeRebased");
        tokens.ShouldContain("isCrossRepository");
        tokens.ShouldContain("labels(first:100)");
        tokens.ShouldContain("mergeable");
        tokens.ShouldContain("mergeStateStatus");
    }
}
