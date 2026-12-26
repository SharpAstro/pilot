using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Each <c>GhCli</c> parser fed what gh really answered (Fixtures/gh/&lt;method&gt;/&lt;state&gt;.json, see the README beside them), so a
/// fake GitHub is built through the real reader and carries only what the real reader fills (pilot #1106). No gh runs here.
/// </summary>
public sealed class GhRecordingTests
{
    internal static string Recording(string method, string state) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh", method, state + ".json"));

    [Fact]
    public void AMergedPullRequestByBranchCarriesItsMergeCommitAndWhenItMerged()
    {
        var pr = GhCli.ParsePullRequestByBranch(Recording("pull-request-by-branch", "merged"));
        pr.Number.ShouldBe(1112);
        pr.State.ShouldBe("MERGED");
        pr.Head.ShouldBe("dbf7ab8fd85ce6f28cac055afd8dc1582f14cb2a");
        pr.MergeCommit.ShouldBe("36ed3a2151c602a2f54b844fc93095f15579d18f");
        pr.MergedAt.ShouldBe(DateTimeOffset.Parse("2026-11-16T14:19:44Z", System.Globalization.CultureInfo.InvariantCulture));
        pr.Labels.ShouldBe(["pilot: queued", "pilot node: DE1"]);
        pr.Draft.ShouldBeFalse();
    }

    [Fact]
    public void TheBasesLatestRunIsTheNewestOneThatEndedInSuccessOrFailureOfTheWorkflow()
    {
        const string list = """
            [{"databaseId":5,"workflowName":"dotnet","conclusion":"cancelled"},
             {"databaseId":4,"workflowName":"release","conclusion":"failure"},
             {"databaseId":3,"workflowName":"dotnet","conclusion":"failure"},
             {"databaseId":2,"workflowName":"dotnet","conclusion":"success"}]
            """;
        GhCli.ParseBaseRun(list, "dotnet").ShouldBe((3L, false));
        GhCli.ParseBaseRun(list, null).ShouldBe((4L, false));
        GhCli.ParseBaseRun(list, "other").ShouldBeNull();
        GhCli.ParseBaseRun("""[{"databaseId":7,"workflowName":"dotnet","conclusion":"success"}]""", "dotnet").ShouldBe((7L, true));
        GhCli.ParseBaseRun("not json", null).ShouldBeNull();
        GhCli.ParseBaseRun("[]", null).ShouldBeNull();
    }

    [Fact]
    public void AClosedPullRequestByBranchWasNeverMergedAndConflicts()
    {
        var pr = GhCli.ParsePullRequestByBranch(Recording("pull-request-by-branch", "closed"));
        (pr.Number, pr.State, pr.Mergeable).ShouldBe((833, "CLOSED", "CONFLICTING"));
        pr.MergeCommit.ShouldBe("");
        pr.MergedAt.ShouldBeNull();
        pr.Labels.ShouldBe([]);
    }

    [Fact]
    public void ADraftPullRequestByBranchIsOpenAndMarkedDraft()
    {
        var pr = GhCli.ParsePullRequestByBranch(Recording("pull-request-by-branch", "draft"));
        (pr.Number, pr.State, pr.Draft).ShouldBe((1113, "OPEN", true));
        pr.Mergeable.ShouldBe("MERGEABLE");
        pr.MergedAt.ShouldBeNull();
        pr.Labels.ShouldBe(["pilot: changes", "pilot node: LE1"]);
    }

    [Fact]
    public void AMergedPullRequestByNumberHasNoMergedAtBecauseItsListNeverAsksForIt()
    {
        var pr = GhCli.ParsePullRequestByNumber(Recording("pull-request-by-number", "merged"));
        (pr.Number, pr.State, pr.Base, pr.HeadRef, pr.Author).ShouldBe((1112, "MERGED", "main", "flight/pil1102", "sebgod"));
        pr.MergedAt.ShouldBeNull();
        pr.MergeCommit.ShouldBe("");
        pr.Title.ShouldStartWith("PIL1102:");
        pr.Url.ShouldBe("https://github.com/SharpAstro/pilot/pull/1112");
        pr.Labels.ShouldBe(["pilot: queued", "pilot node: DE1"]);
        pr.Fork.ShouldBeFalse();
    }

    [Fact]
    public void AClosedPullRequestByNumberIsClosed()
    {
        var pr = GhCli.ParsePullRequestByNumber(Recording("pull-request-by-number", "closed"));
        (pr.Number, pr.State, pr.HeadRef, pr.Draft).ShouldBe((833, "CLOSED", "flight/pil819-notes", false));
        // Read, and none on it: not the null of a read that did not say.
        pr.Labels.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public void ADraftPullRequestByNumberIsDraft()
    {
        var pr = GhCli.ParsePullRequestByNumber(Recording("pull-request-by-number", "draft"));
        (pr.Number, pr.State, pr.Draft, pr.Fork).ShouldBe((1113, "OPEN", true, false));
    }

    [Fact]
    public void AForkPullRequestIsCrossRepositoryAndItsAuthorIsNamedByLogin()
    {
        var pr = GhCli.ParsePullRequestByNumber(Recording("pull-request-by-number", "cross-repository"));
        (pr.Number, pr.State, pr.Fork, pr.Author, pr.Base).ShouldBe((137628, "OPEN", true, "some-user", "release/11.0"));
        pr.Url.ShouldBe("https://github.com/dotnet/runtime/pull/137628");
    }

    [Fact]
    public void MergedPullRequestsAreTheirNumberHeadBranchAndHeadCommit()
    {
        var merged = GhCli.ParseMergedPullRequests(Recording("merged-pull-requests", "merged"));
        merged.ShouldNotBeEmpty();
        merged[0].ShouldBe(new MergedPullRequest(1112, "flight/pil1102", "dbf7ab8fd85ce6f28cac055afd8dc1582f14cb2a"));
        merged.ShouldAllBe(p => p.HeadRef.Length > 0 && p.HeadOid.Length > 0);
    }

    [Fact]
    public void NoMergedPullRequestsIsAnEmptyList() =>
        GhCli.ParseMergedPullRequests(Recording("merged-pull-requests", "none")).ShouldBeEmpty();

    [Fact]
    public void TheOpenDraftPullRequestCarriesItsLabelsAndItsChecksRollup()
    {
        var open = GhCli.ParseOpenPullRequests(Recording("open-pull-requests", "draft"));
        var pr = open.ShouldHaveSingleItem();
        (pr.Number, pr.Draft, pr.Head).ShouldBe((1113, true, "flight/pil1096"));
        pr.Title.ShouldStartWith("PIL1096:");
        pr.Url.ShouldBe("https://github.com/SharpAstro/pilot/pull/1113");
        pr.Labels.ShouldBe(["pilot: changes", "pilot node: LE1"]);
        pr.Checks.ShouldBe(Pilot.Contracts.ChoiceStatus.Failing);
    }

    [Fact]
    public void NoOpenPullRequestsIsAnEmptyList() =>
        GhCli.ParseOpenPullRequests(Recording("open-pull-requests", "none")).ShouldBeEmpty();

    [Fact]
    public void ACompletedWorkflowRunCarriesItsIdNameConclusionAndWhenItEnded()
    {
        var run = GhCli.ParseWorkflowRuns(Recording("workflow-runs", "completed")).ShouldHaveSingleItem();
        run.ShouldBe(new WorkflowRun(43880928715, "v2 (.NET)", "completed", "success", "https://github.com/SharpAstro/pilot/actions/runs/43880928715", "pull_request",
            DateTimeOffset.Parse("2026-11-16T14:08:10Z", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void ARunStateIsReadFromGhsTabSeparatedAttemptStatusAndUpdatedAt()
    {
        var done = RunState.Parse("2\tcompleted\t2026-11-22T14:06:41Z\n").ShouldNotBeNull();
        (done.Attempt, done.Completed, done.UpdatedAt).ShouldBe((2, true, new DateTimeOffset(2026, 11, 22, 14, 6, 41, TimeSpan.Zero)));
        RunState.Parse("3\tin_progress\t2026-11-22T14:06:41Z").ShouldNotBeNull().Completed.ShouldBeFalse();
        RunState.Parse("").ShouldBeNull();
        RunState.Parse("0\tcompleted\t2026-11-22T14:06:41Z").ShouldBeNull();
        RunState.Parse("2\tcompleted\tnot a time").ShouldBeNull();
    }

    [Fact]
    public void ACiRunCarriesItsRunAttemptAndOneWithoutItIsOnItsFirst()
    {
        var json = Recording("ci-runs", "completed");
        GhCli.CiRunOf(GhCli.ParseCiRuns(json.Replace("\"run_attempt\":1", "\"run_attempt\":3", StringComparison.Ordinal), DateTimeOffset.UnixEpoch).ShouldHaveSingleItem(), 0)
            .Attempt.ShouldBe(3);
        GhCli.CiRunOf(GhCli.ParseCiRuns(json.Replace("\"run_attempt\":1,", "", StringComparison.Ordinal), DateTimeOffset.UnixEpoch).ShouldHaveSingleItem(), 0)
            .Attempt.ShouldBe(1);
    }

    [Fact]
    public void ACompletedCiRunCarriesItsStartAndEnd()
    {
        var row = GhCli.ParseCiRuns(Recording("ci-runs", "completed"), DateTimeOffset.UnixEpoch).ShouldHaveSingleItem();
        GhCli.CiRunOf(row, 2.5).ShouldBe(new CiRun(43884565698, "v2 (.NET)", "completed", "success", "push",
            DateTimeOffset.Parse("2026-11-16T14:19:45Z", System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2026-11-16T14:29:34Z", System.Globalization.CultureInfo.InvariantCulture), 2.5, WorkflowPath: ".github/workflows/v2.yml"));
    }

    [Fact]
    public void ARunningCiRunHasNoConclusionAndNoEnd()
    {
        var run = GhCli.CiRunOf(GhCli.ParseCiRuns(Recording("ci-runs", "running"), DateTimeOffset.UnixEpoch).ShouldHaveSingleItem(), 0);
        (run.Status, run.Conclusion, run.CompletedAt).ShouldBe(("in_progress", null, null));
    }

    [Fact]
    public void NoCiRunsIsAnEmptyList() =>
        GhCli.ParseCiRuns(Recording("ci-runs", "none"), DateTimeOffset.UnixEpoch).ShouldBeEmpty();

    [Fact]
    public void NoWorkflowRunsIsAnEmptyList() =>
        GhCli.ParseWorkflowRuns(Recording("workflow-runs", "none")).ShouldBeEmpty();

    [Fact]
    public void ChecksAllPassedOrSkippedArePassing()
    {
        var summary = GhCli.ParseChecks(Recording("checks", "passed")).ShouldNotBeNull();
        (summary.Status, summary.Done, summary.Total).ShouldBe((Pilot.Contracts.ChoiceStatus.Passing, 12, 12));
        summary.FailedName.ShouldBeNull();
    }

    [Fact]
    public void ChecksWithAFailureAreFailingAndNameTheFirstFailedOne()
    {
        var summary = GhCli.ParseChecks(Recording("checks", "failed")).ShouldNotBeNull();
        summary.Status.ShouldBe(Pilot.Contracts.ChoiceStatus.Failing);
        summary.FailedName.ShouldBe("gate");
        summary.FailedLink.ShouldNotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("merged", MergeKinds.Merged, false)]
    [InlineData("closed", MergeKinds.Closed, false)]
    [InlineData("draft", MergeKinds.Blocked, true)]
    public void TheMergeStateOfARecordedPullRequestIsTheOneGitHubSays(string state, string kind, bool draft)
    {
        var merge = GhCli.ParseMergeState(Recording("merge-state", state)).ShouldNotBeNull();
        (merge.Kind, merge.Draft).ShouldBe((kind, draft));
    }

    [Fact]
    public void AnAutoMergeRequestIsArmedAndNullIsNot()
    {
        GhCli.ParseAutoMergeArmed(Recording("auto-merge-armed", "armed")).ShouldBe(true);
        GhCli.ParseAutoMergeArmed(Recording("auto-merge-armed", "not-armed")).ShouldBe(false);
    }

    [Theory]
    [InlineData("queue-queued", true)]
    [InlineData("queue-idle", false)]
    [InlineData("queue-dropped", false)]
    public void TheMergeQueueRecordingsParseToTheirState(string file, bool queued)
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh", file + ".json"));
        var state = GhCli.ParseMergeQueue(json).ShouldNotBeNull();
        state.Queued.ShouldBe(queued);
    }

    [Fact]
    public void AnOpenPullRequestOverRestIsMergeableWithItsHeadBaseAndLabelsAndNoMergeCommit()
    {
        var pr = GhCli.ParseRestPullRequest(Recording("rest-pull-request", "open"));
        pr.Number.ShouldBe(1482);
        pr.State.ShouldBe("OPEN");
        pr.Head.ShouldBe("4613281f1bcb4967232574ed4df0a6e2773488b6");
        pr.Url.ShouldBe("https://github.com/SharpAstro/pilot/pull/1482");
        pr.Mergeable.ShouldBe("MERGEABLE");
        pr.Base.ShouldBe("main");
        pr.Draft.ShouldBeFalse();
        pr.Labels.ShouldBe(["pilot node: SE1"]);
        // REST's merge_commit_sha of an open PR is its test merge: GraphQL's mergeCommit is never set before the merge.
        pr.MergeCommit.ShouldBe("");
        pr.MergedAt.ShouldBeNull();
        pr.Author.ShouldBe("sebgod");
        pr.HeadRef.ShouldBe("flight/pil1396");
        pr.Title.ShouldStartWith("PIL1396");
        pr.Fork.ShouldBeFalse();
        pr.Rebaseable.ShouldBeNull();
    }

    [Fact]
    public void AMergedPullRequestOverRestIsMergedWithItsMergeCommitAndUnknownMergeability()
    {
        var pr = GhCli.ParseRestPullRequest(Recording("rest-pull-request", "merged"));
        pr.State.ShouldBe("MERGED");
        pr.MergeCommit.ShouldBe("957d5d4a254d57740ed2fb343d8041536237d474");
        pr.MergedAt.ShouldBe(DateTimeOffset.Parse("2026-11-29T17:57:38Z", System.Globalization.CultureInfo.InvariantCulture));
        pr.Mergeable.ShouldBe("UNKNOWN");
    }

    [Fact]
    public void AClosedPullRequestOverRestIsClosedAndAConflictIsConflicting()
    {
        var pr = GhCli.ParseRestPullRequest(Recording("rest-pull-request", "closed"));
        pr.State.ShouldBe("CLOSED");
        pr.MergedAt.ShouldBeNull();
        pr.MergeCommit.ShouldBe("");
        pr.Mergeable.ShouldBe("CONFLICTING");
    }

    [Fact]
    public void ADirtyMergeableStateIsConflictingWhateverMergeableSays()
    {
        var unknown = Recording("rest-pull-request", "open").Replace("\"mergeable\":true", "\"mergeable\":null", StringComparison.Ordinal);
        GhCli.ParseRestPullRequest(unknown).Mergeable.ShouldBe("UNKNOWN");
        GhCli.ParseRestPullRequest(unknown.Replace("\"blocked\"", "\"dirty\"", StringComparison.Ordinal)).Mergeable.ShouldBe("CONFLICTING");
    }

    [Fact]
    public void AHeadFromAnotherRepoOrOneThatIsGoneIsAFork()
    {
        var json = Recording("rest-pull-request", "open");
        const string headRepo = "\"repo\":{\"full_name\":\"SharpAstro/pilot\"}},\"base\"";
        json.ShouldContain(headRepo);
        GhCli.ParseRestPullRequest(json.Replace(headRepo, "\"repo\":{\"full_name\":\"some-user/pilot\"}},\"base\"", StringComparison.Ordinal)).Fork.ShouldBeTrue();
        GhCli.ParseRestPullRequest(json.Replace(headRepo, "\"repo\":null},\"base\"", StringComparison.Ordinal)).Fork.ShouldBeTrue();
    }

    [Fact]
    public void TheListOfABranchGivesItsPullRequestAndNoneGivesNull()
    {
        var pr = GhCli.ParseRestPullRequestList(Recording("rest-pull-request-list", "merged")).ShouldNotBeNull();
        pr.Number.ShouldBe(1496);
        pr.State.ShouldBe("MERGED");
        pr.Head.ShouldBe("a0d1a2f58561a9e058c5f32b0902fe25a5509924");
        pr.Labels.ShouldBe(["pilot: queued", "pilot node: DE1"]);
        GhCli.ParseRestPullRequestList(Recording("rest-pull-request-list", "none")).ShouldBeNull();
    }

    [Fact]
    public void AnOpenPullRequestOfTheBranchComesBeforeANewerClosedOneAndElseTheNewestWins()
    {
        var open = Recording("rest-pull-request", "open").Trim();
        var closed = Recording("rest-pull-request", "closed").Trim().Replace("\"number\":833", "\"number\":2000", StringComparison.Ordinal);
        GhCli.ParseRestPullRequestList($"[{closed},{open}]").ShouldNotBeNull().Number.ShouldBe(1482);
        var older = closed.Replace("\"number\":2000", "\"number\":7", StringComparison.Ordinal);
        GhCli.ParseRestPullRequestList($"[{older},{closed}]").ShouldNotBeNull().Number.ShouldBe(2000);
    }

    [Fact]
    public void AGreenHeadsRestChecksAreAllPassOrSkippingAndTheStatusIsOneOfThem()
    {
        var json = GhCli.ParseRestChecks(Recording("rest-check-runs", "green"), Recording("rest-commit-status", "green"));
        var summary = GhCli.ParseChecks(json).ShouldNotBeNull();
        summary.Status.ShouldBe(Pilot.Contracts.ChoiceStatus.Passing);
        summary.FailedName.ShouldBeNull();
        GhCli.ParseFailedChecks(json).ShouldBeEmpty();
        json.ShouldContain("\"name\":\"pilot/review\"");
    }

    [Fact]
    public void ARedHeadsRestChecksReadFailingAndListTheFailedOnesWithRunAndJobIds()
    {
        var json = GhCli.ParseRestChecks(Recording("rest-check-runs", "red"), Recording("rest-commit-status", "red"));
        var summary = GhCli.ParseChecks(json).ShouldNotBeNull();
        summary.Status.ShouldBe(Pilot.Contracts.ChoiceStatus.Failing);
        summary.FailedName.ShouldBe("gate");
        var failed = GhCli.ParseFailedChecks(json);
        failed.Select(f => f.Name).ShouldBe(["gate", "slow (ubuntu-latest, all)"]);
        failed.ShouldAllBe(f => f.RunId == 46160107966);
        failed.Select(f => f.JobId).ShouldBe([141028731948L, 141025377391L]);
        GhCli.FailedRuns(json).ShouldBe(["46160107966"]);
    }

    [Theory]
    [InlineData("completed", "success", "pass")]
    [InlineData("completed", "failure", "fail")]
    [InlineData("completed", "timed_out", "fail")]
    [InlineData("completed", "action_required", "fail")]
    [InlineData("completed", "startup_failure", "fail")]
    [InlineData("completed", "cancelled", "cancel")]
    [InlineData("completed", "skipped", "skipping")]
    [InlineData("completed", "neutral", "skipping")]
    [InlineData("in_progress", null, "pending")]
    [InlineData("queued", null, "pending")]
    public void ACheckRunIsBucketedByItsConclusionAndARunNotCompletedIsPending(string status, string? conclusion, string bucket)
    {
        var run = $$"""{"check_runs":[{"id":1,"name":"x","status":"{{status}}","conclusion":{{(conclusion is null ? "null" : $"\"{conclusion}\"")}},"html_url":"https://github.com/o/r/actions/runs/5/job/6"}]}""";
        GhCli.ParseRestChecks(run, """{"statuses":[]}""").ShouldContain($"\"bucket\":\"{bucket}\"");
    }

    [Theory]
    [InlineData("success", "pass")]
    [InlineData("failure", "fail")]
    [InlineData("error", "fail")]
    [InlineData("pending", "pending")]
    public void ACommitStatusIsBucketedByItsStateAndKeepsItsTarget(string state, string bucket)
    {
        var json = GhCli.ParseRestChecks("""{"check_runs":[]}""", $$"""{"statuses":[{"context":"c","state":"{{state}}","target_url":"https://ci/1"}]}""");
        json.ShouldBe($$"""[{"bucket":"{{bucket}}","name":"c","link":"https://ci/1"}]""");
    }

    // #885: DIR.Lib's build ran on the PR's push, then two label events skipped it on the same head; the latest run per name read skipped.
    private static string Build(int id, string conclusion) =>
        $$"""{"id":{{id}},"name":"build","status":"completed","conclusion":"{{conclusion}}","html_url":"https://github.com/o/r/actions/runs/{{id}}/job/{{id}}"}""";

    [Theory]
    [InlineData("failure", "fail")]
    [InlineData("success", "pass")]
    public void ASkippedRerunNeverHidesTheResultOfARunThatRan(string first, string bucket)
    {
        foreach (var runs in (string[])[$$"""{"check_runs":[{{Build(3, first)}},{{Build(7, "skipped")}},{{Build(9, "skipped")}}]}""", $$"""{"check_runs":[{{Build(9, "skipped")}},{{Build(3, first)}},{{Build(7, "skipped")}}]}"""])
        {
            GhCli.ParseRestChecks(runs, """{"statuses":[]}""").ShouldBe($$"""[{"bucket":"{{bucket}}","name":"build","link":"https://github.com/o/r/actions/runs/3/job/3"}]""");
        }
    }

    [Fact]
    public void ANameEveryRunOfWhichSkippedIsSkippingAndALaterRunThatRanStillCounts()
    {
        GhCli.ParseRestChecks($$"""{"check_runs":[{{Build(3, "skipped")}},{{Build(7, "skipped")}}]}""", """{"statuses":[]}""").ShouldContain("\"bucket\":\"skipping\"");
        GhCli.ParseRestChecks($$"""{"check_runs":[{{Build(3, "failure")}},{{Build(5, "skipped")}},{{Build(7, "success")}}]}""", """{"statuses":[]}""")
            .ShouldContain("\"bucket\":\"pass\"");
    }

    [Fact]
    public void OnlyTheLatestRunOfANameCountsAndNoChecksIsNoSummary()
    {
        const string runs = """{"check_runs":[{"id":9,"name":"build","status":"completed","conclusion":"success","html_url":"https://github.com/o/r/actions/runs/2/job/9"},{"id":3,"name":"build","status":"completed","conclusion":"failure","html_url":"https://github.com/o/r/actions/runs/1/job/3"}]}""";
        GhCli.ParseChecks(GhCli.ParseRestChecks(runs, """{"statuses":[]}""")).ShouldNotBeNull().Status.ShouldBe(Pilot.Contracts.ChoiceStatus.Passing);
        GhCli.ParseChecks(GhCli.ParseRestChecks("""{"check_runs":[]}""", """{"statuses":[]}""")).ShouldBeNull();
        GhCli.ParseChecks(GhCli.ParseRestChecks("not json", "{}")).ShouldBe(ChecksSummary.Unread);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePilotReviewStatusIsCountedAsACheckButIsNoCiWhicheverIsListedFirst(bool statusFirst)
    {
        (string, string)[] list = [("fail", PilotMarks.StatusContext), ("pass", "build")];
        var only = GhAnswers.ChecksWithStatus(statusFirst ? list : [.. list.Reverse()]).ShouldNotBeNull();
        (only.Status, only.Ci, only.Done, only.Total).ShouldBe((ChoiceStatus.Failing, ChoiceStatus.Passing, 2, 2));
        only.FailedName.ShouldBe(PilotMarks.StatusContext, "nothing else failed, so it is the one named");

        (string, string)[] both = [("fail", PilotMarks.StatusContext), ("fail", "build (linux)")];
        var beside = GhAnswers.ChecksWithStatus(statusFirst ? both : [.. both.Reverse()]).ShouldNotBeNull();
        (beside.Status, beside.Ci, beside.FailedName).ShouldBe((ChoiceStatus.Failing, ChoiceStatus.Failing, "build (linux)"));

        var pending = GhAnswers.ChecksWithStatus(("fail", PilotMarks.StatusContext), ("pending", "build")).ShouldNotBeNull();
        (pending.Status, pending.Ci).ShouldBe((ChoiceStatus.Failing, ChoiceStatus.Pending));
        GhCli.ParseChecks("").ShouldBeSameAs(ChecksSummary.Unread);
    }
}
