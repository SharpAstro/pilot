using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A repo's open PRs from the held read (#1810): the row mapped as gh's list maps a PR, the bound, and one checks reading.</summary>
public sealed class HeldPullRequestsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private static PullRequestRow Row(string repo, int number, string? head = "feature", int done = 0, int total = 0, string? failed = null) => new()
    {
        Repo = repo, Number = number, Title = $"PR {number}", Url = $"https://github.com/{repo}/pull/{number}", Head = head,
        Kind = PullRequestKind.Ready, Label = "Ready", ChecksDone = done, ChecksTotal = total, FailedCheck = failed, Draft = number == 3, Labels = ["pilot: a"],
    };

    private static PullRequestsRow Held(DateTimeOffset readAt, string repo, string by, params PullRequestRow[] rows) =>
        new() { ReadAt = readAt, PullRequests = rows, RepoReads = [new PullRequestRepoRead(repo, readAt, by)] };

    [Fact]
    public void ARowIsMappedFieldByFieldAndAMissingHeadIsEmpty()
    {
        var status = HeldPullRequests.Status(Row("SharpAstro/pilot", 3, head: null, done: 2, total: 2));

        (status.Number, status.Title, status.Head, status.Url, status.Draft).ShouldBe((3, "PR 3", "", "https://github.com/SharpAstro/pilot/pull/3", true));
        status.Labels.ShouldBe(["pilot: a"]);
        status.Checks.ShouldBe(ChoiceStatus.Passing);
    }

    [Fact]
    public void ChecksAreFailingWhenOneFailedPendingWhileSomeRunPassingWhenDoneAndNullWithNone()
    {
        HeldPullRequests.Status(Row("a/b", 1, done: 3, total: 4, failed: "build")).Checks.ShouldBe(ChoiceStatus.Failing);
        HeldPullRequests.Status(Row("a/b", 1, done: 3, total: 4)).Checks.ShouldBe(ChoiceStatus.Pending);
        HeldPullRequests.Status(Row("a/b", 1, done: 4, total: 4)).Checks.ShouldBe(ChoiceStatus.Passing);
        HeldPullRequests.Status(Row("a/b", 1)).Checks.ShouldBeNull();
    }

    [Fact]
    public void AFreshReadGivesThePrsOfTheRepoNewestFirstMatchedInAnyCaseAndByAnyNode()
    {
        var row = Held(Now.AddMinutes(-1), "SharpAstro/Pilot", "LAPTOP", Row("SharpAstro/Pilot", 5), Row("sharpastro/pilot", 9), Row("SharpAstro/other", 7));

        HeldPullRequests.Of(row, "sharpastro/pilot", Now, TimeSpan.FromMinutes(4)).ShouldNotBeNull().Select(p => p.Number).ShouldBe([9, 5]);
    }

    [Fact]
    public void ARepoReadWithNoOpenPrIsEmptyNotNull()
    {
        HeldPullRequests.Of(Held(Now, "a/b", "DE1"), "a/b", Now, TimeSpan.FromMinutes(1)).ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public void ARepoWithNoStampOrAStaleOneOrNoRowIsNull()
    {
        var row = Held(Now.AddMinutes(-10), "a/b", "DE1", Row("a/b", 1), Row("c/d", 2));

        HeldPullRequests.Of(row, "a/b", Now, TimeSpan.FromMinutes(9)).ShouldBeNull();
        HeldPullRequests.Of(row, "a/b", Now, TimeSpan.FromMinutes(10)).ShouldNotBeNull();
        HeldPullRequests.Of(row, "c/d", Now, TimeSpan.FromHours(1)).ShouldBeNull();
        HeldPullRequests.Of(row, null, Now, TimeSpan.FromHours(1)).ShouldBeNull();
        HeldPullRequests.Of(null, "a/b", Now, TimeSpan.FromHours(1)).ShouldBeNull();
    }

    [Fact]
    public void TheBoundIsOnePassPlusTheLiveReadForAFlyingRepoAndTheKeptReadsCapForAnyOther()
    {
        HeldPullRequests.Bound(flying: true, TimeSpan.FromMinutes(3), 3).ShouldBe(TimeSpan.FromMinutes(3) + PullRequestWatch.DefaultLiveInterval);
        HeldPullRequests.Bound(flying: false, TimeSpan.FromMinutes(3), 3).ShouldBe(TimeSpan.FromMinutes(18));
    }

    // A check of a PR's rollup: its name, status, conclusion and when it started (a commit status carries a state only).
    private sealed record Check(string Name, string? Status, string? Conclusion, string? Started = null, string? State = null);

    private static Check Run(string name, string conclusion, string started = "2026-12-13T10:00:00Z") => new(name, "COMPLETED", conclusion, started);

    public static TheoryData<string, string?> Cases => new()
    {
        { "success", ChoiceStatus.Passing },
        { "success-skipped", ChoiceStatus.Passing },
        { "success-neutral", ChoiceStatus.Passing },
        { "all-skipped", ChoiceStatus.Passing },
        { "pending", ChoiceStatus.Pending },
        { "failure", ChoiceStatus.Failing },
        { "rerun", ChoiceStatus.Passing },
        { "status-only", ChoiceStatus.Passing },
        { "none", null },
    };

    private static Check[] ChecksOf(string name) => name switch
    {
        "success" => [Run("build", "SUCCESS"), Run("test", "SUCCESS")],
        "success-skipped" => [Run("build", "SUCCESS"), Run("publish", "SKIPPED")],
        "success-neutral" => [Run("build", "SUCCESS"), Run("lint", "NEUTRAL")],
        "all-skipped" => [Run("publish", "SKIPPED")],
        "pending" => [Run("build", "SUCCESS"), new Check("test", "IN_PROGRESS", null, "2026-12-13T10:00:00Z")],
        "failure" => [Run("build", "SUCCESS"), Run("test", "FAILURE")],
        "rerun" => [Run("test", "FAILURE", "2026-12-13T09:00:00Z"), Run("test", "SUCCESS", "2026-12-13T10:00:00Z")],
        "status-only" => [new Check("ci/legacy", null, null, null, "SUCCESS")],
        _ => [],
    };

    // The answer of GitHub's search for one PR with these checks, and gh pr list's for the same PR.
    private static string SearchAnswer(Check[] checks)
    {
        var nodes = new JsonArray([.. checks.Select(c => c.State is { } state
            ? new JsonObject { ["__typename"] = "StatusContext", ["context"] = c.Name, ["state"] = state }
            : new JsonObject
            {
                ["__typename"] = "CheckRun", ["name"] = c.Name, ["status"] = c.Status, ["conclusion"] = c.Conclusion, ["startedAt"] = c.Started,
                ["checkSuite"] = new JsonObject { ["workflowRun"] = new JsonObject { ["workflow"] = new JsonObject { ["name"] = "CI" } } },
            })]);
        var commit = checks.Length == 0
            ? new JsonObject { ["oid"] = new string('a', 40), ["statusCheckRollup"] = null }
            : new JsonObject { ["oid"] = new string('a', 40), ["statusCheckRollup"] = new JsonObject { ["state"] = "SUCCESS", ["contexts"] = new JsonObject { ["nodes"] = nodes } } };
        return new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["search"] = new JsonObject
                {
                    ["issueCount"] = 1,
                    ["pageInfo"] = new JsonObject { ["hasNextPage"] = false, ["endCursor"] = null },
                    ["nodes"] = new JsonArray(new JsonObject
                    {
                        ["number"] = 112, ["title"] = "T", ["url"] = "https://github.com/SharpAstro/demo/pull/112",
                        ["repository"] = new JsonObject { ["nameWithOwner"] = "SharpAstro/demo" },
                        ["author"] = new JsonObject { ["login"] = "sebgod" }, ["isDraft"] = false,
                        ["createdAt"] = "2026-10-27T19:56:26Z", ["updatedAt"] = "2026-10-28T06:00:00Z",
                        ["headRefName"] = "feature-112", ["baseRefName"] = "main", ["mergeable"] = "MERGEABLE", ["mergeStateStatus"] = "CLEAN",
                        ["reviewDecision"] = null, ["isInMergeQueue"] = false, ["mergeQueueEntry"] = null, ["autoMergeRequest"] = null,
                        ["commits"] = new JsonObject { ["nodes"] = new JsonArray(new JsonObject { ["commit"] = commit }) },
                        ["labels"] = new JsonObject { ["nodes"] = new JsonArray(new JsonObject { ["name"] = "pilot: x" }) },
                    }),
                },
            },
        }.ToJsonString();
    }

    private static string GhAnswer(Check[] checks) => new JsonArray(new JsonObject
    {
        ["number"] = 112, ["title"] = "T", ["isDraft"] = false, ["headRefName"] = "feature-112", ["url"] = "https://github.com/SharpAstro/demo/pull/112",
        ["statusCheckRollup"] = new JsonArray([.. checks.Select(c => c.State is { } state
            ? new JsonObject { ["__typename"] = "StatusContext", ["context"] = c.Name, ["state"] = state }
            : new JsonObject { ["__typename"] = "CheckRun", ["name"] = c.Name, ["status"] = c.Status, ["conclusion"] = c.Conclusion ?? "", ["startedAt"] = c.Started, ["workflowName"] = "CI" })]),
        ["labels"] = new JsonArray(new JsonObject { ["name"] = "pilot: x" }),
    }).ToJsonString();

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheRowsChecksStateEqualsWhatGhsListSaysForTheSameChecks(string name, string? expected)
    {
        var checks = ChecksOf(name);
        var fromSearch = HeldPullRequests.Status(PullRequestSearch.Parse(SearchAnswer(checks)).PullRequests.Single());
        var fromGh = GhCli.ParseOpenPullRequests(GhAnswer(checks)).Single();

        fromGh.Checks.ShouldBe(expected);
        fromSearch.Checks.ShouldBe(fromGh.Checks);
        (fromSearch.Number, fromSearch.Title, fromSearch.Head, fromSearch.Url, fromSearch.Draft)
            .ShouldBe((fromGh.Number, fromGh.Title, fromGh.Head, fromGh.Url, fromGh.Draft));
        fromSearch.Labels.ShouldBe(fromGh.Labels);
    }
}
