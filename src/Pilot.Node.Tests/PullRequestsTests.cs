using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The Pull requests page's data (#252): GitHub's search answer read per state, the one merge-state reader, the grouping and
/// ordering and the Needs me filter every client shares, and the node's watch that keeps the row current.
/// </summary>
public sealed class PullRequestsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Noon = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2p-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        // A node just disposed can still hold a clone for a moment on Windows (its git or watcher handles): the delete is tried
        // again for a few seconds, then left, as a temp folder is no reason to fail a test (#546's run 41183059493).
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                TestDirs.DeleteTree(_root);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 50)
                {
                    return;
                }
                Thread.Sleep(100);
            }
        }
    }

    // A recorded answer of GitHub's search: Fixtures/PullRequests/<name>.json.
    private static string Recorded(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PullRequests", name + ".json"));

    private static PullRequestRow Read(string name) => PullRequestSearch.Parse(Recorded(name)).PullRequests.Single();

    [Fact]
    public void TheRowCarriesTheLastCommitsOidAndWhetherItComesFromAFork()
    {
        var own = Read("ready");
        own.HeadSha.ShouldBe("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        own.Fork.ShouldBeNull();

        var json = Recorded("ready");
        json.ShouldContain("\"isDraft\": false");
        PullRequestSearch.Parse(json.Replace("\"isDraft\": false", "\"isDraft\": false, \"isCrossRepository\": true")).PullRequests.Single().Fork.ShouldBe(true);
        PullRequestSearch.Parse(json.Replace("\"isDraft\": false", "\"isDraft\": false, \"isCrossRepository\": false")).PullRequests.Single().Fork.ShouldBe(false);
        PullRequestSearch.Query.ShouldContain("isCrossRepository");
    }

    // ---- the answer, one per state

    [Theory]
    [InlineData("draft", PullRequestKind.Draft, "Draft", false)]
    [InlineData("checks-running", PullRequestKind.ChecksRunning, "Checks running 4/8", false)]
    [InlineData("checks-failed", PullRequestKind.ChecksFailed, "Checks failed: test (ubuntu)", false)]
    [InlineData("ready", PullRequestKind.Ready, "Ready", true)]
    [InlineData("in-merge-queue", PullRequestKind.InMergeQueue, "In merge queue #2", false)]
    [InlineData("conflicts", PullRequestKind.Conflicts, "Conflicts", true)]
    [InlineData("behind", PullRequestKind.Behind, "Behind", false)]
    [InlineData("changes-requested", PullRequestKind.ChangesRequested, "Changes requested", true)]
    // A failing pilot/review status is a failed check to the card's reader, which comes before a review's request for changes.
    [InlineData("review-failed", PullRequestKind.ChecksFailed, "Checks failed: pilot/review", false)]
    [InlineData("approved", PullRequestKind.Ready, "Ready", true)]
    // Approved, but a required check or rule still holds it: waiting, not ready.
    [InlineData("approved-held", PullRequestKind.AwaitingCheck, "Waiting for a required check", false)]
    [InlineData("blocked", PullRequestKind.AwaitingCheck, "Waiting for a required check", false)]
    [InlineData("armed", PullRequestKind.Armed, "Auto-merge armed", false)]
    public void PullRequestsAreReadFromTheRecordedAnswerOfEachStateWithOneLabelAndTheNeedsMeFlag(string answer, PullRequestKind kind, string label, bool needsMe)
    {
        var pr = Read(answer);

        (pr.Kind, pr.Label, pr.NeedsMe).ShouldBe((kind, label, needsMe));
    }

    [Fact]
    public void ARecordedPullRequestCarriesItsFieldsItsCheckCountAndPilotsReviewWhichIsACheckToo()
    {
        var pr = Read("ready");

        (pr.Repo, pr.Number, pr.Title, pr.Author, pr.Head, pr.Base, pr.Draft).ShouldBe(("SharpAstro/demo", 104, "Ready to merge", "sebgod", "feature-104", "main", false));
        pr.Url.ShouldBe("https://github.com/SharpAstro/demo/pull/104");
        pr.CreatedAt.ShouldBe(new DateTimeOffset(2026, 10, 27, 19, 56, 26, TimeSpan.Zero));
        pr.UpdatedAt.ShouldBe(new DateTimeOffset(2026, 10, 28, 6, 0, 0, TimeSpan.Zero));
        // build, test, a skipped publish and the pilot/review status: a card counts that status among its checks, so the page does.
        (pr.ChecksDone, pr.ChecksTotal, pr.FailedCheck).ShouldBe((4, 4, null));
        (pr.Review, pr.ReviewUrl).ShouldBe((PullRequestReview.Passed, "https://github.com/SharpAstro/demo/pull/104#issuecomment-9"));
    }

    [Theory]
    [InlineData("draft", PullRequestReview.Reviewing)]
    [InlineData("review-failed", PullRequestReview.Changes)]
    [InlineData("changes-requested", null)]
    [InlineData("conflicts", null)]
    public void PilotsReviewIsReadFromItsStatusOnTheLastCommit(string answer, string? review) => Read(answer).Review.ShouldBe(review);

    /// <summary>
    /// A review still running is shown as "in progress": the stored value beside the word review read "review reviewing" in pilot prs, the GUI's
    /// Review cell and the refusal of a merge. One function words it for each of them.
    /// </summary>
    [Theory]
    [InlineData(PullRequestReview.Reviewing, "in progress")]
    [InlineData(PullRequestReview.Passed, "passed")]
    [InlineData(PullRequestReview.Changes, "changes")]
    [InlineData(null, "none")]
    public void AReviewIsShownInAWordThatReadsBesideTheWordReview(string? review, string word) => PullRequestReview.Word(review).ShouldBe(word);

    [Fact]
    public void AFailedCheckIsNamedAndLinkedToItsRunWhileOthersStillRun()
    {
        var pr = Read("checks-failed");

        pr.FailedCheck.ShouldBe("test (ubuntu)");
        pr.FailedUrl.ShouldStartWith("https://github.com/SharpAstro/demo/actions/runs/");
        // The cancelled run after it is a failure too, but the first named is the one shown.
        (pr.ChecksDone, pr.ChecksTotal).ShouldBe((3, 4));
    }

    [Fact]
    public void ACheckThatFailedAndPassedOnAReRunCountsOnceAsPassedLikeTheCardReadsIt()
    {
        // The rollup lists the failed run and its re-run as two entries of one name (the failed one listed last here): only the one
        // that started last counts, as GhCli.RollupChecks reads it, so the page says Ready where the flight's card does.
        var pr = Read("rerun-passed");

        (pr.Kind, pr.Label, pr.NeedsMe).ShouldBe((PullRequestKind.Ready, "Ready", true));
        (pr.ChecksDone, pr.ChecksTotal, pr.FailedCheck).ShouldBe((4, 4, null));
    }

    [Fact]
    public void ASearchPageSaysWhereTheNextOneStartsAndTheLastSaysNone()
    {
        var first = PullRequestSearch.Parse(Recorded("page-1"));
        var second = PullRequestSearch.Parse(Recorded("page-2"));

        (first.PullRequests.Single().Number, first.Next).ShouldBe((110, "Y3Vyc29yOjE="));
        second.PullRequests.Single().Number.ShouldBe(111);
        second.Next.ShouldBeNull();
    }

    [Fact]
    public void ANodeWhoseOwnStateIsMergedIsNoRowAndIsNamedAsGone()
    {
        var page = PullRequestSearch.Parse(Recorded("merged-node"));

        page.PullRequests.Select(p => p.Number).ShouldBe([210]);
        page.Gone.ShouldBe([new PullRequestSearch.GonePullRequest("SharpAstro/demo", 211, "MERGED")]);
        PullRequestSearch.Parse(Recorded("page-1")).Gone.ShouldBeEmpty();
    }

    [Fact]
    public void ANodeThatIsNoPullRequestIsSkippedAndAnAnswerThatIsNoSearchIsRefusedInGitHubsWords()
    {
        PullRequestSearch.Parse(Recorded("empty-node")).PullRequests.Select(p => p.Number).ShouldBe([112]);
        Should.Throw<FlightException>(() => PullRequestSearch.Parse(Recorded("errors"))).Message.ShouldContain("API rate limit exceeded");
        Should.Throw<FlightException>(() => PullRequestSearch.Parse("<html>")).Message.ShouldContain("no JSON");
    }

    [Fact]
    public void TheLiveAnswerForAUserWithFivePullRequestsReadsAsGitHubShowsThem()
    {
        var read = PullRequestSearch.Parse(Recorded("recorded-sebgod")).PullRequests;

        read.Length.ShouldBe(5);
        read.Select(p => (p.Repo, p.Label)).ShouldBe(
        [
            ("sebgod/azure-docs", "Ready"),
            ("sebgod/servian-bench-aks-tf-demo", "Checking merge state"),
            ("sebgod/mercury", "Ready"),
            ("sebgod/node-opcua", "Checking merge state"),
            ("sebgod/nlpviz", "Conflicts"),
        ]);
        // No CI on these: nothing running, nothing failed.
        read.ShouldAllBe(p => p.ChecksTotal == 0 && p.FailedCheck == null);
    }

    // The one reader: the page's kind and label are what a flight's card reads from the same GitHub facts.
    private static (MergeState? Card, PullRequestMergeState Page) Of(bool draft = false, string? mergeable = "MERGEABLE", string? status = "CLEAN", string? decision = null,
        bool queued = false, int? position = null, bool armed = false, params (string Bucket, string? Name, string? Link)[] checks)
    {
        var merge = GhCli.ReadMergeState(new MergeFacts("OPEN", draft, status, mergeable, decision, armed, checks), queued ? GhAnswers.MergeQueue("queued", position: position ?? 1) : null);
        return (merge, PullRequestSearch.Say(merge, draft));
    }

    private static (string, string?, string?) Pass(string name = "build") => ("pass", name, null);

    [Fact]
    public void TheMergeStateReaderTakesTheFirstThatHoldInTheOrderTheCardDocuments()
    {
        // A draft is a draft on the page whatever else is true; a PR in the queue is in it.
        Of(draft: true, mergeable: "CONFLICTING", checks: [("fail", "build", null)]).Page.Label.ShouldBe("Draft");
        Of(queued: true, position: 1, mergeable: "CONFLICTING", checks: [Pass()]).Page.Label.ShouldBe("In merge queue #1");
        Of(queued: true, checks: [Pass()]).Page.Label.ShouldBe("In merge queue #1");
        // The card's order: conflicts, behind, a failed check, then changes requested, then what waits.
        Of(mergeable: "CONFLICTING", decision: "CHANGES_REQUESTED", checks: [Pass()]).Page.Label.ShouldBe("Conflicts");
        Of(status: "BEHIND", decision: "CHANGES_REQUESTED", checks: [Pass()]).Page.Label.ShouldBe("Behind");
        Of(status: "BEHIND", checks: [("fail", "build", null)]).Page.Label.ShouldBe("Behind");
        Of(decision: "CHANGES_REQUESTED", checks: [("fail", "build", null)]).Page.Label.ShouldBe("Checks failed: build");
        Of(decision: "CHANGES_REQUESTED", checks: [Pass()]).Page.Label.ShouldBe("Changes requested");
        Of(checks: [("fail", "build", null), ("pending", "test", null), Pass("lint")]).Page.Label.ShouldBe("Checks failed: build");
        Of(checks: [("pending", "build", null), Pass("test"), Pass("lint")]).Page.Label.ShouldBe("Checks running 2/3");
        // Auto-merge armed says so, whatever the merge box says of the rest; a failed check still blocks it.
        Of(armed: true, status: "BLOCKED", checks: [Pass()]).Page.Label.ShouldBe("Auto-merge armed");
        Of(armed: true, checks: [("pending", "build", null)]).Page.Label.ShouldBe("Auto-merge armed");
        Of(armed: true, checks: [("fail", "build", null)]).Page.Label.ShouldBe("Checks failed: build");
        // What is left is ready, a review wanted when the repo requires one, or a required check GitHub has yet to create.
        Of(checks: [Pass()]).Page.Label.ShouldBe("Ready");
        Of(decision: "APPROVED", checks: [Pass()]).Page.Label.ShouldBe("Ready");
        Of(decision: "REVIEW_REQUIRED", status: "BLOCKED", checks: [Pass()]).Page.Label.ShouldBe("Review required");
        Of(mergeable: "UNKNOWN", status: "UNKNOWN", checks: [Pass()]).Page.Label.ShouldBe("Checking merge state");
        // Only ready, changes requested and conflicts wait on the person.
        Of(checks: [Pass()]).Page.NeedsMe.ShouldBeTrue();
        Of(decision: "CHANGES_REQUESTED", checks: [Pass()]).Page.NeedsMe.ShouldBeTrue();
        Of(mergeable: "CONFLICTING", checks: [Pass()]).Page.NeedsMe.ShouldBeTrue();
        new[] { Of(draft: true), Of(queued: true), Of(checks: [("fail", "build", null)]), Of(checks: [("pending", "build", null)]), Of(status: "BEHIND"), Of(armed: true, checks: [Pass()]),
            Of(decision: "APPROVED", status: "BLOCKED", checks: [Pass()]), Of(status: "BLOCKED", checks: [Pass()]),
            Of(decision: "REVIEW_REQUIRED", status: "BLOCKED", checks: [Pass()]), Of(mergeable: "UNKNOWN", status: "UNKNOWN", checks: [Pass()]) }.ShouldAllBe(s => !s.Page.NeedsMe);
    }

    [Fact]
    public void AMergeablePrThatCannotBeRebasedOnARebaseBaseReadsRebaseOnlyAndItsWordsAreTheOwners()
    {
        var merge = GhCli.ReadMergeState(new MergeFacts("OPEN", false, "CLEAN", "MERGEABLE", null, false, [Pass()], false, true));
        var page = PullRequestSearch.Say(merge, false);

        (page.Kind, page.Label, page.NeedsMe).ShouldBe((PullRequestKind.RebaseOnly, PullRequestStates.RebaseOnlyChip, false));
        // A wait, not a thing asked of the person: ranked beside the other waits, below a real conflict and below ready.
        PullRequestStates.Rank(PullRequestKind.RebaseOnly).ShouldBe(PullRequestStates.Rank(PullRequestKind.ChecksRunning));
        PullRequestStates.Rank(PullRequestKind.RebaseOnly).ShouldBeGreaterThan(PullRequestStates.Rank(PullRequestKind.Conflicts));
        // A real conflict is still Conflicts and still needs the person.
        var conflict = PullRequestSearch.Say(GhCli.ReadMergeState(new MergeFacts("OPEN", false, "DIRTY", "CONFLICTING", null, false, [Pass()], false, true)), false);
        (conflict.Kind, conflict.NeedsMe).ShouldBe((PullRequestKind.Conflicts, true));
    }

    [Fact]
    public void TheSearchReadsCanBeRebasedAndAsksTheBaseOnlyOfAPrThatIsMergeableYetNotRebaseable()
    {
        var json = SearchWith(mergeable: "MERGEABLE", canBeRebased: "false");
        PullRequestSearch.NotRebaseable(json).ShouldBe([("x/y", "main")]);

        PullRequestSearch.Parse(json, (repo, baseRef) => repo == "x/y" && baseRef == "main").PullRequests.Single().Kind.ShouldBe(PullRequestKind.RebaseOnly);
        // A squash base (the lookup says no), or no lookup at all, is a PR that is ready.
        PullRequestSearch.Parse(json, (_, _) => false).PullRequests.Single().Kind.ShouldBe(PullRequestKind.Ready);
        PullRequestSearch.Parse(json).PullRequests.Single().Kind.ShouldBe(PullRequestKind.Ready);
        // Rebaseable, or conflicting, asks nothing.
        PullRequestSearch.NotRebaseable(SearchWith(mergeable: "MERGEABLE", canBeRebased: "true")).ShouldBeEmpty();
        PullRequestSearch.NotRebaseable(SearchWith(mergeable: "CONFLICTING", canBeRebased: "false")).ShouldBeEmpty();
        PullRequestSearch.Parse(SearchWith(mergeable: "CONFLICTING", canBeRebased: "false"), (_, _) => true).PullRequests.Single().Kind.ShouldBe(PullRequestKind.Conflicts);
        PullRequestSearch.Query.ShouldContain("canBeRebased");
    }

    private static string SearchWith(string mergeable, string canBeRebased) =>
        $$$$$$"""{"data":{"search":{"issueCount":1,"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[{"number":7,"state":"OPEN","title":"t","url":"https://github.com/x/y/pull/7","repository":{"nameWithOwner":"x/y"},"author":{"login":"a"},"isDraft":false,"createdAt":"2026-11-01T00:00:00Z","updatedAt":"2026-11-01T00:00:00Z","headRefName":"h","baseRefName":"main","labels":{"nodes":[]},"mergeable":"{{{{{{mergeable}}}}}}","canBeRebased":{{{{{{canBeRebased}}}}}},"mergeStateStatus":"{{{{{{(mergeable == "CONFLICTING" ? "DIRTY" : "CLEAN")}}}}}}","reviewDecision":null,"isInMergeQueue":false,"mergeQueueEntry":null,"autoMergeRequest":null,"commits":{"nodes":[{"commit":{"oid":"abc","statusCheckRollup":{"state":"SUCCESS","contexts":{"nodes":[{"__typename":"CheckRun","name":"build","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"u"}]}}}}]}}]}}}""";

    [Fact]
    public void APullRequestGitHubHoldsAsBlockedWithNoReviewInTheWayWaitsForItsRequiredCheckAndIsNeitherReadyNorNeedsMe()
    {
        // Recorded: BLOCKED, no review decision, every check green: the window before the required gate check is created.
        var pr = Read("blocked");

        (pr.Kind, pr.Label, pr.NeedsMe).ShouldBe((PullRequestKind.AwaitingCheck, "Waiting for a required check", false));
        new PullRequestsRow { PullRequests = [pr], ReadAt = Noon }.Groups(needsMeOnly: true).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("blocked")]
    [InlineData("armed")]
    [InlineData("approved")]
    [InlineData("approved-held")]
    [InlineData("checks-running")]
    [InlineData("checks-failed")]
    [InlineData("conflicts")]
    [InlineData("behind")]
    [InlineData("changes-requested")]
    [InlineData("review-failed")]
    [InlineData("in-merge-queue")]
    public void APullRequestOnThePageAndItsCardReadTheSameMergeStateFromTheSameFacts(string answer)
    {
        // The card's reader and the page's are one: the page's row is the card's merge state said in the page's words.
        var pr = Read(answer);
        var json = JsonDocument.Parse(Recorded(answer)).RootElement.GetProperty("data").GetProperty("search").GetProperty("nodes")[0];
        var contexts = json.GetProperty("commits").GetProperty("nodes")[0].GetProperty("commit").GetProperty("statusCheckRollup").GetProperty("contexts").GetProperty("nodes");
        var checks = contexts.EnumerateArray().Select(c => c.GetProperty("__typename").GetString() == "CheckRun"
            ? (GhCli.CheckBucket(Str(c, "conclusion"), Str(c, "status")), Str(c, "name"), Str(c, "detailsUrl"))
            : (GhCli.CheckBucket(Str(c, "state"), null), Str(c, "context"), Str(c, "targetUrl"))).ToList();
        var card = GhCli.ReadMergeState(
            new MergeFacts("OPEN", json.GetProperty("isDraft").GetBoolean(), Str(json, "mergeStateStatus"), Str(json, "mergeable"), Str(json, "reviewDecision"),
                json.GetProperty("autoMergeRequest").ValueKind == JsonValueKind.Object, checks),
            json.GetProperty("isInMergeQueue").GetBoolean() ? GhAnswers.MergeQueue("queued", position: json.GetProperty("mergeQueueEntry").GetProperty("position").GetInt32()) : null);

        PullRequestSearch.Say(card, pr.Draft).ShouldBe(new PullRequestMergeState(pr.Kind, pr.Label, pr.NeedsMe));
    }

    private static string? Str(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // ---- grouping, ordering, Needs me

    private static PullRequestRow Row(string repo, int number, PullRequestKind kind, int updatedHoursAgo = 1) => new()
    {
        Repo = repo, Number = number, Title = $"PR {number}", Url = $"https://github.com/{repo}/pull/{number}", Kind = kind, Label = kind.ToString(),
        NeedsMe = kind is PullRequestKind.Ready or PullRequestKind.ChangesRequested or PullRequestKind.Conflicts,
        UpdatedAt = Noon - TimeSpan.FromHours(updatedHoursAgo),
    };

    private static PullRequestsRow RowOf(params PullRequestRow[] prs) => new() { Orgs = ["SharpAstro"], PullRequests = prs, ReadAt = Noon };

    [Fact]
    public void PullRequestsAreGroupedByRepoAndTheReposOrderedByThePullRequestThatMostNeedsThePerson()
    {
        var row = RowOf(
            Row("SharpAstro/draftsonly", 1, PullRequestKind.Draft, 1),
            Row("SharpAstro/running", 2, PullRequestKind.ChecksRunning, 1),
            Row("SharpAstro/mixed", 3, PullRequestKind.Conflicts, 5),
            Row("SharpAstro/mixed", 4, PullRequestKind.Draft, 1),
            Row("SharpAstro/mixed", 5, PullRequestKind.ChangesRequested, 9),
            Row("SharpAstro/ready", 6, PullRequestKind.Ready, 30),
            Row("sharpastro/READY", 7, PullRequestKind.Behind, 2));

        var groups = row.Groups();

        // The repos by name, whatever their PRs' states, so a group never moves when one changes.
        groups.Select(g => g.Repo).ShouldBe(["SharpAstro/draftsonly", "SharpAstro/mixed", "SharpAstro/ready", "SharpAstro/running"]);
        // A repo is one group however GitHub cases it; within it the PR that most needs the person first: ready, then behind.
        groups[2].PullRequests.Select(p => p.Number).ShouldBe([6, 7]);
        groups[1].PullRequests.Select(p => p.Number).ShouldBe([5, 3, 4]);
    }

    [Fact]
    public void ReposGoByNameWhateverWasUpdatedLast()
    {
        var row = RowOf(
            Row("SharpAstro/b", 1, PullRequestKind.Ready, 5),
            Row("SharpAstro/a", 2, PullRequestKind.Ready, 5),
            Row("SharpAstro/c", 3, PullRequestKind.Ready, 1));

        row.Groups().Select(g => g.Repo).ShouldBe(["SharpAstro/a", "SharpAstro/b", "SharpAstro/c"]);
    }

    [Fact]
    public void TheNeedsMeFilterKeepsReadyChangesRequestedAndConflictsAndDropsTheReposLeftEmpty()
    {
        var row = RowOf(
            Row("SharpAstro/a", 1, PullRequestKind.Ready),
            Row("SharpAstro/a", 2, PullRequestKind.ChecksRunning),
            Row("SharpAstro/b", 3, PullRequestKind.Draft),
            Row("SharpAstro/c", 4, PullRequestKind.Conflicts),
            Row("SharpAstro/c", 5, PullRequestKind.ChangesRequested),
            Row("SharpAstro/d", 6, PullRequestKind.ReviewRequired));

        var groups = row.Groups(needsMeOnly: true);

        groups.Select(g => g.Repo).ShouldBe(["SharpAstro/a", "SharpAstro/c"]);
        groups.SelectMany(g => g.PullRequests).Select(p => p.Number).ShouldBe([1, 5, 4]);
        RowOf().Groups().ShouldBeEmpty();
    }

    [Fact]
    public void RepoGroupsAreGroupedOnceMoreByOrgTheOrgWithThePullRequestThatMostNeedsThePersonFirstAndEachWithItsCounts()
    {
        var row = new PullRequestsRow
        {
            Orgs = ["sharpastro", "sebgod", "acme"], ReadAt = Noon,
            PullRequests =
            [
                Row("sebgod/a", 1, PullRequestKind.Conflicts, 2),
                Row("SharpAstro/draft", 2, PullRequestKind.Draft, 1),
                Row("SharpAstro/ready", 3, PullRequestKind.Ready, 8),
                Row("sharpastro/READY", 4, PullRequestKind.ChecksRunning, 1),
                Row("sebgod/b", 5, PullRequestKind.Conflicts, 1),
                Row("acme/x", 6, PullRequestKind.Ready, 20),
            ],
        };

        var orgs = row.OrgGroups();

        // The orgs by name, whatever their PRs' states, so an org never moves when one changes.
        orgs.Select(o => o.Org).ShouldBe(["acme", "sebgod", "SharpAstro"]);
        // Each org's repos are Groups' order (by name), the repos of an org as Groups has them.
        orgs[2].Repos.Select(g => g.Repo).ShouldBe(["SharpAstro/draft", "SharpAstro/ready"]);
        orgs[1].Repos.Select(g => g.Repo).ShouldBe(["sebgod/a", "sebgod/b"]);
        orgs.SelectMany(o => o.Repos).Select(g => g.Repo).ShouldBe(row.Groups().Select(g => g.Repo), ignoreOrder: true);
        // The words of the summary, over the org's PRs, so header and summary read alike.
        orgs[2].Counts.ShouldBe("3 open · 1 ready · 1 checks running");
        orgs[1].Counts.ShouldBe("2 open · 2 conflicts");
        row.Summary().ShouldBe(PullRequestsRow.Counts(row.PullRequests));
        orgs.All(o => o.Error is null).ShouldBeTrue();
    }

    [Fact]
    public void AnOrgWithNoPullRequestOrWhoseReadFailedIsStillListedAfterTheOnesWithPullRequestsAndAFailedOneKeepsItsLastReadPullRequests()
    {
        var row = new PullRequestsRow
        {
            Orgs = ["zeta", "SharpAstro", "alpha", "sebgod"], ReadAt = Noon,
            PullRequests = [Row("SharpAstro/a", 1, PullRequestKind.Draft), Row("sebgod/m", 2, PullRequestKind.Ready)],
            Errors = [new PullRequestsError { Org = "sebgod", Message = "gh offline\nretry" }, new PullRequestsError { Org = "Sebgod", Message = "rate limited" }, new PullRequestsError { Org = "elsewhere", Message = "no access" }],
        };

        var orgs = row.OrgGroups();

        orgs.Select(o => o.Org).ShouldBe(["sebgod", "SharpAstro", "alpha", "elsewhere", "zeta"]);
        // A failed org keeps what was read of it, and says why (once however it is cased, on one line).
        orgs[0].ShouldSatisfyAllConditions(o => o.Error.ShouldBe("gh offline retry rate limited"), o => o.Repos.Single().PullRequests.Single().Number.ShouldBe(2), o => o.Counts.ShouldBe("1 open · 1 ready"));
        orgs[1].Error.ShouldBeNull();
        // No PR: nothing to show under it, and it counts none.
        orgs[2].ShouldSatisfyAllConditions(o => o.Repos.ShouldBeEmpty(), o => o.Counts.ShouldBe("0 open"), o => o.Error.ShouldBeNull());
        // An error naming an org that is not among Orgs is one too.
        orgs[3].Error.ShouldBe("no access");
    }

    [Fact]
    public void TheNeedsMeOrgGroupsKeepOnlyTheOrgsWithAPullRequestThatNeedsThePersonOrWhoseReadFailed()
    {
        var row = new PullRequestsRow
        {
            Orgs = ["SharpAstro", "sebgod", "quiet", "down"], ReadAt = Noon,
            PullRequests = [Row("SharpAstro/a", 1, PullRequestKind.Ready), Row("SharpAstro/a", 2, PullRequestKind.ChecksRunning), Row("sebgod/m", 3, PullRequestKind.Draft)],
            Errors = [new PullRequestsError { Org = "down", Message = "offline" }],
        };

        var orgs = row.OrgGroups(needsMeOnly: true);

        orgs.Select(o => o.Org).ShouldBe(["SharpAstro", "down"]);
        // The shown repos are the ones that need the person; the counts are still of everything the org has open.
        orgs[0].Repos.Single().PullRequests.Select(p => p.Number).ShouldBe([1]);
        orgs[0].Counts.ShouldBe("2 open · 1 ready · 1 checks running");
        orgs[1].Repos.ShouldBeEmpty();
        RowOf().OrgGroups().Single().ShouldSatisfyAllConditions(o => o.Org.ShouldBe("SharpAstro"), o => o.Counts.ShouldBe("0 open"), o => o.Repos.ShouldBeEmpty());
        RowOf().OrgGroups(needsMeOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public void MergeKeepsTheNewestReadStampOfEachRepoAndTheStampsSurviveTheWire()
    {
        var old = new PullRequestRepoRead("SharpAstro/pilot", Noon - TimeSpan.FromMinutes(5), "A", false);
        var newer = new PullRequestRepoRead("sharpastro/pilot", Noon, "B", true);
        var other = new PullRequestRepoRead("SharpAstro/other", Noon, "A");
        var mine = new PullRequestsRow { ReadAt = Noon, RepoReads = [old, other] };
        var theirs = new PullRequestsRow { ReadAt = Noon, RepoReads = [newer] };
        var merged = PullRequestsRow.Merge([mine, theirs]).ShouldNotBeNull();
        merged.RepoReads.Length.ShouldBe(2);
        merged.RepoReads.Single(r => r.Repo.EndsWith("/pilot", StringComparison.OrdinalIgnoreCase)).By.ShouldBe("B");
        // A row without the list (an older node) reads as none.
        JsonSerializer.Deserialize("{\"readAt\":\"2026-10-28T12:00:00+00:00\"}", PilotJsonContext.Default.PullRequestsRow).ShouldNotBeNull().RepoReads.ShouldBeEmpty();
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(mine, PilotJsonContext.Default.PullRequestsRow), PilotJsonContext.Default.PullRequestsRow).ShouldNotBeNull();
        back.RepoReads.ShouldBe(mine.RepoReads);
    }

    [Fact]
    public void RowsOfSeveralNodesMergeIntoOneWithTheNewestReadOfEachPullRequestAndTheFlightEitherKnew()
    {
        var mine = new PullRequestsRow
        {
            Orgs = ["SharpAstro"], ReadAt = Noon - TimeSpan.FromMinutes(1),
            PullRequests = [Row("SharpAstro/pilot", 1, PullRequestKind.ChecksRunning) with { Flight = "PIL1" }, Row("SharpAstro/pilot", 2, PullRequestKind.Draft)],
        };
        var theirs = new PullRequestsRow
        {
            Orgs = ["sharpastro", "sebgod"], ReadAt = Noon,
            PullRequests = [Row("SharpAstro/pilot", 1, PullRequestKind.Ready), Row("sebgod/mercury", 3, PullRequestKind.Ready)],
            Errors = [new PullRequestsError { Org = "sebgod", Message = "offline" }],
        };

        var merged = PullRequestsRow.Merge([mine, null, theirs]).ShouldNotBeNull();

        merged.PullRequests.Length.ShouldBe(3);
        // The later read says ready; the flight is the one only this node knew.
        merged.PullRequests.Single(p => p.Number == 1).ShouldSatisfyAllConditions(p => p.Kind.ShouldBe(PullRequestKind.Ready), p => p.Flight.ShouldBe("PIL1"));
        // The orgs as the newest read spelled them, once however they are cased.
        merged.Orgs.ShouldBe(["sharpastro", "sebgod"]);
        merged.Errors.Single().Message.ShouldBe("offline");
        // The per-org errors and the rate-limit note of every node stand, an error once however its org is cased.
        var limited = PullRequestsRow.Merge([mine with { Note = "Rate-limited by GitHub until 14:05; reading again then" }, theirs with { Errors = [.. theirs.Errors, new PullRequestsError { Org = "SEBGOD", Message = "offline" }, new PullRequestsError { Org = "acme", Message = "no access" }] }]).ShouldNotBeNull();
        limited.Errors.Select(e => e.Message).ShouldBe(["offline", "no access"]);
        limited.Note.ShouldBe("Rate-limited by GitHub until 14:05; reading again then");
        limited.OrgGroups().Single(o => o.Org == "sebgod").Error.ShouldBe("offline");
        // As old as the oldest read, so a node that stopped reading shows as stale.
        merged.ReadAt.ShouldBe(Noon - TimeSpan.FromMinutes(1));
        PullRequestsRow.Merge([null, null]).ShouldBeNull();
        PullRequestsRow.Merge([mine]).ShouldBeSameAs(mine);
    }

    // ---- the row on the wire

    [Fact]
    public void TheRowTravelsTheStreamInTheSnapshotAndAsADeltaAndRoundTripsThroughTheContractsJson()
    {
        var row = RowOf(Row("SharpAstro/a", 1, PullRequestKind.InMergeQueue) with { Review = PullRequestReview.Passed, Flight = "A1" });
        var mirror = new NodeMirror();

        mirror.Apply(new SnapshotEvent { Seq = 4, At = Noon, Stream = "s", Sessions = [], Notes = [], PullRequests = row });
        mirror.PullRequests.ShouldBe(row);

        var later = row with { ReadAt = Noon.AddMinutes(1), PullRequests = [] };
        var delta = JsonSerializer.Deserialize(JsonSerializer.Serialize<NodeEvent>(new PullRequestsChangedEvent { Seq = 5, At = Noon, Row = later }, PilotJsonContext.Default.NodeEvent), PilotJsonContext.Default.NodeEvent).ShouldNotBeNull();
        mirror.Apply(delta);
        mirror.PullRequests.ShouldNotBeNull().ReadAt.ShouldBe(later.ReadAt);

        var json = JsonSerializer.Serialize(row, PilotJsonContext.Default.PullRequestsRow);
        json.ShouldContain("\"kind\":\"InMergeQueue\"");
        // Records compare an array by reference, so the labels are compared on their own.
        var back = JsonSerializer.Deserialize(json, PilotJsonContext.Default.PullRequestsRow).ShouldNotBeNull().PullRequests.Single();
        back.Labels.ShouldBe(row.PullRequests.Single().Labels);
        (back with { Labels = row.PullRequests.Single().Labels }).ShouldBe(row.PullRequests.Single());
    }

    [Fact]
    public void TheNodePutsTheRowOnTheStreamWhenItChangesAndRenewsItsReadTimeWellBeforeItGoesStale()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var row = RowOf(Row("SharpAstro/a", 1, PullRequestKind.Ready));

        state.PutPullRequests(row);
        var seq = state.Seq;
        // Read again a minute on with nothing new: not a delta each minute.
        state.PutPullRequests(row with { ReadAt = row.ReadAt.AddMinutes(1) });
        state.Seq.ShouldBe(seq);
        // The same PRs two minutes on: the read time is renewed, as a client marks a row over five minutes old stale.
        state.PutPullRequests(row with { ReadAt = row.ReadAt.AddMinutes(2) });
        state.Seq.ShouldBe(seq + 1);
        // A changed PR is a delta at once.
        state.PutPullRequests(row with { ReadAt = row.ReadAt.AddMinutes(2), PullRequests = [Row("SharpAstro/a", 1, PullRequestKind.Behind)] });
        state.Seq.ShouldBe(seq + 2);
        state.Snapshot().PullRequests.ShouldNotBeNull().PullRequests.Single().Kind.ShouldBe(PullRequestKind.Behind);
    }

    private sealed class CountingSink : INodeEventSink
    {
        public int Written;
        public int Capacity => 1024;
        public bool TryWrite(byte[] message) { Written++; return true; }
        public void Overflowed() { }
    }

    [Fact]
    public void ARenewedStampIsPutOnTheStreamForAnAttachedClientAndOnlyKeptInTheStateWithNone()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var row = RowOf(Row("SharpAstro/a", 1, PullRequestKind.Ready)) with { RepoReads = [new PullRequestRepoRead("SharpAstro/a", Noon, "A1", false)] };
        state.PutPullRequests(row);
        var seq = state.Seq;
        var renewed = row with { ReadAt = row.ReadAt.AddMinutes(1), RepoReads = [new PullRequestRepoRead("SharpAstro/a", Noon.AddMinutes(1), "A1", false)] };

        // No client: the state holds the renewed stamps (a peer asks for them), and the journal gets nothing.
        state.PutPullRequests(renewed);
        state.Seq.ShouldBe(seq);
        state.Snapshot().PullRequests.ShouldNotBeNull().RepoReads.Single().ReadAt.ShouldBe(Noon.AddMinutes(1));

        // A client attached: the same renewal is a delta (by design: a peer following this node is a client, and takes a read by its stamps).
        var sink = new CountingSink();
        using var subscription = state.Subscribe(state.Seq, state.Stream, sink);
        var before = sink.Written;
        state.PutPullRequests(renewed with { ReadAt = row.ReadAt.AddMinutes(1), RepoReads = [new PullRequestRepoRead("SharpAstro/a", Noon.AddMinutes(1).AddSeconds(30), "A1", false)] });
        state.Seq.ShouldBe(seq + 1);
        sink.Written.ShouldBe(before + 1);
        // Stamps within the lag are not renewed at all.
        state.PutPullRequests(renewed with { RepoReads = [new PullRequestRepoRead("SharpAstro/a", Noon.AddMinutes(1).AddSeconds(31), "A1", false)] });
        state.Seq.ShouldBe(seq + 1);
    }

    // ---- the node's watch

    // A folder that looks like a clone: a .git folder, with an origin on GitHub.
    private string Clone(string owner, string name)
    {
        var git = Directory.CreateDirectory(Path.Combine(_root, name, ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), $"[remote \"origin\"]\n\turl = https://github.com/{owner}/{name}.git\n");
        return Path.Combine(_root, name);
    }

    private PullRequestWatch Watch(NodeState state, FakeGitHub github, TimeProvider? time = null, bool flown = true, string machine = "")
    {
        // A repo is tracked once pilot has worked in it (#429's rule, narrowed 2026-10-29): each clone made so far has a landed flight,
        // unless the test is about a clone pilot never worked in.
        if (flown)
        {
            foreach (var clone in Directory.EnumerateDirectories(_root).Where(d => Directory.Exists(Path.Combine(d, ".git"))))
            {
                if (!state.Flights().Any(f => string.Equals(f.RepoPath, clone, StringComparison.OrdinalIgnoreCase)))
                {
                    var name = Path.GetFileName(clone);
                    // A code no flight has yet. A code from the name's hash collided now and then (string hashes are
                    // randomised per process), and the second clone's flight then replaced the first's, untracking it.
                    var n = 1;
                    while (state.Flights().Any(f => f.Code == $"OLD{n}"))
                    {
                        n++;
                    }
                    state.PutFlight(new FlightRow
                    {
                        Code = $"OLD{n}", Repo = name, RepoPath = clone, Issue = 1,
                        Branch = $"flight/old-{name}", Worktree = Path.Combine(clone, ".claude", "worktrees", "old"), Base = "origin/main",
                        State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch,
                    });
                }
            }
        }
        return new(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), github, time ?? TimeProvider.System) { Machine = machine };
    }

    [Fact]
    public async Task EachReadStampsTheReposItReadWithThisNodeAndWhetherItFliesInThemAndARepoNotReadKeepsItsStampFromBefore()
    {
        var pilot = Clone("SharpAstro", "pilot");
        Clone("sebgod", "mercury");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        state.PutFlight(new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = pilot, Issue = 1, Branch = "flight/pil1", Worktree = Path.Combine(pilot, ".claude", "worktrees", "pil1"),
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        var github = new FakeGitHub();
        github.PutPullRequest(Row("SharpAstro/pilot", 1, PullRequestKind.Ready));
        var time = new TimerTime(Noon);
        var watch = Watch(state, github, time, machine: "LE1");

        // Both repos read now, by this node; it flies a flight in pilot (mercury's flight has landed).
        var row = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();
        row.RepoReads.ShouldBe([new PullRequestRepoRead("sebgod/mercury", Noon, "LE1", false), new PullRequestRepoRead("SharpAstro/pilot", Noon, "LE1", true)]);
        state.Snapshot().PullRequests.ShouldNotBeNull().RepoReads.ShouldBe(row.RepoReads);

        // A minute on the search fails: nothing is read, and each repo keeps the stamp of the read before.
        time.Advance(TimeSpan.FromMinutes(1));
        github.SearchFail.Add("SharpAstro/pilot");
        var failed = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();
        failed.ReadAt.ShouldBe(Noon.AddMinutes(1));
        failed.RepoReads.ShouldBe(row.RepoReads);

        // Read again: stamped anew.
        time.Advance(TimeSpan.FromMinutes(1));
        github.SearchFail.Clear();
        (await watch.RefreshAsync(Ct)).ShouldNotBeNull().RepoReads.Select(r => (r.Repo, r.ReadAt)).ShouldBe([("sebgod/mercury", Noon.AddMinutes(2)), ("SharpAstro/pilot", Noon.AddMinutes(2))]);
    }

    [Fact]
    public async Task AClonePilotNeverFlewInNorReviewedInIsNotSearched()
    {
        // The owner (2026-10-29), seeing WebAssembly's wabt and wasi-libc on the page: "why do we have web assembly in here?". A clone
        // that only sits under a repo root is someone else's; only the repos of pilot's flights and PR reviews are read.
        var pilot = Clone("SharpAstro", "pilot");
        Clone("WebAssembly", "wabt");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        state.PutFlight(new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = pilot, Issue = 1, Branch = "flight/pil1", Worktree = Path.Combine(pilot, ".claude", "worktrees", "pil1"),
            Base = "origin/main", State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        var github = new FakeGitHub();
        github.PutPullRequests([Row("SharpAstro/pilot", 1, PullRequestKind.Ready), Row("WebAssembly/wabt", 2622, PullRequestKind.Conflicts)]);

        var row = (await Watch(state, github, flown: false).RefreshAsync(Ct)).ShouldNotBeNull();

        github.Searches.Single().ShouldBe(["SharpAstro/pilot"]);
        row.PullRequests.Select(p => p.Repo).ShouldBe(["SharpAstro/pilot"]);
        row.Orgs.ShouldBe(["SharpAstro"]);
    }

    [Fact]
    public async Task TheWatchSearchesTheTrackedReposInOneBatchAndMapsAFlightBranchToItsFlight()
    {
        var pilot = Clone("SharpAstro", "pilot");
        Clone("SharpAstro", "tianwen");
        Clone("sebgod", "mercury");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "elsewhere", ".git")).FullName, "config"), "[remote \"origin\"]\n\turl = git@example.com:x/y.git\n");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        state.PutFlight(new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = pilot, Issue = 1, Branch = "flight/pil1", Worktree = Path.Combine(pilot, ".claude", "worktrees", "pil1"),
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        var github = new FakeGitHub();
        github.PutPullRequests([Row("SharpAstro/pilot", 7, PullRequestKind.Ready) with { Head = "flight/pil1" }, Row("SharpAstro/tianwen", 8, PullRequestKind.Draft) with { Head = "flight/pil1" }, Row("sebgod/mercury", 9, PullRequestKind.Behind)]);

        var row = (await Watch(state, github).RefreshAsync(Ct)).ShouldNotBeNull();

        // One search for the three repos with a GitHub origin; the clone whose origin is elsewhere is not in it.
        github.Searches.Single().ShouldBe(["sebgod/mercury", "SharpAstro/pilot", "SharpAstro/tianwen"]);
        row.Orgs.ShouldBe(["sebgod", "SharpAstro"]);
        row.PullRequests.Select(p => (p.Number, p.Flight)).ShouldBe([(7, "PIL1"), (8, null), (9, null)], ignoreOrder: true);
        state.PullRequests().ShouldBe(row);
        // And the same row is the stream's snapshot.
        state.Snapshot().PullRequests.ShouldBe(row);
        // It says who gh reads as, which the Pull requests page's Mine pill goes by.
        row.Viewer.ShouldBe("controller");
    }

    [Fact]
    public async Task TheRowSaysNoViewerWhenGhCannotSayWhoItReadsAsAndMineIsThenWhatIsNoFlights()
    {
        Clone("SharpAstro", "pilot");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub { Login = null };
        github.PutPullRequest(Row("SharpAstro/pilot", 7, PullRequestKind.Ready) with { Author = "sebgod" });

        var row = (await Watch(state, github).RefreshAsync(Ct)).ShouldNotBeNull();

        row.Viewer.ShouldBeNull();
        var own = row.PullRequests[0];
        row.IsMine(own).ShouldBeTrue();
        row.IsMine(own with { Flight = "PIL1" }).ShouldBeFalse();
        // With one, it is the author's login whatever the case, flight or none.
        (row with { Viewer = "SebGod" }).IsMine(own with { Flight = "PIL1" }).ShouldBeTrue();
        (row with { Viewer = "ada" }).IsMine(own).ShouldBeFalse();
    }

    [Fact]
    public void TheCountsAndTheAgeAreReadOneWayForEveryClient()
    {
        var row = new PullRequestsRow
        {
            ReadAt = Noon,
            PullRequests = [Row("a/b", 1, PullRequestKind.Ready), Row("a/b", 2, PullRequestKind.Ready), Row("a/b", 3, PullRequestKind.ChecksRunning), Row("a/b", 4, PullRequestKind.Conflicts), Row("a/b", 5, PullRequestKind.Draft)],
        };

        row.Summary().ShouldBe("5 open · 2 ready · 1 checks running · 1 conflicts");
        PullRequestsRow.Age(Noon - TimeSpan.FromSeconds(20), Noon).ShouldBe("just now");
        PullRequestsRow.Age(Noon - TimeSpan.FromMinutes(7), Noon).ShouldBe("7m ago");
        PullRequestsRow.Age(Noon - TimeSpan.FromHours(3.5), Noon).ShouldBe("3h ago");
        PullRequestsRow.Age(Noon - TimeSpan.FromDays(2), Noon).ShouldBe("2d ago");
        PullRequestsRow.Age(null, Noon).ShouldBe("");
        // The newest read's viewer, whichever node knew it.
        PullRequestsRow.Merge([row with { Viewer = "sebgod", ReadAt = Noon - TimeSpan.FromMinutes(2) }, row with { Viewer = null }]).ShouldNotBeNull().Viewer.ShouldBe("sebgod");
    }

    [Fact]
    public async Task EveryOrgOfABatchThatCannotBeSearchedIsNamedInTheRowAndKeepsTheLastReadOfItsPullRequestsWhileTheOtherBatchesAreReadAfresh()
    {
        // Twelve repos of two orgs, named long enough that they take more than one search.
        var long1 = Enumerable.Range(0, 6).Select(i => $"SharpAstro/repo-with-a-rather-long-name-{i}").ToArray();
        var long2 = Enumerable.Range(0, 6).Select(i => $"sebgod/another-quite-long-repository-name-{i}").ToArray();
        foreach (var repo in long1.Concat(long2))
        {
            Clone(repo.Split('/')[0], repo.Split('/')[1]);
        }
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        for (var i = 0; i < 6; i++)
        {
            github.PutPullRequest(Row(long1[i], i + 1, PullRequestKind.Ready));
            github.PutPullRequest(Row(long2[i], i + 101, PullRequestKind.Ready));
        }
        var watch = Watch(state, github);
        await watch.RefreshAsync(Ct);
        github.Searches.Count.ShouldBeGreaterThan(1);
        var first = github.Searches.Count;

        // One repo of the batch the first of the sorted repos is in fails it; every other batch is read again.
        var failing = github.Searches.ToArray()[0][0];
        github.SearchFail.Add(failing);
        foreach (var key in github.PullRequestsOnGitHub.Keys.Where(k => k.Number is 2)) { github.RemovePullRequest(key.Repo, key.Number); }
        var row = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();

        var batch = github.Searches.ToArray()[first];
        var failedOrgs = batch.Select(r => r.Split('/')[0]).Distinct().Order().ToArray();
        row.Errors.Select(e => e.Org).Order().ToArray().ShouldBe(failedOrgs);
        row.Errors.ShouldAllBe(e => e.Message == $"gh could not search the PRs of {batch.Length} repos: offline");
        // The failed batch's PRs stand as they were read, PR 2 included (it is closed now, but this read could not say); the rest are read afresh.
        row.PullRequests.Count(p => batch.Contains(p.Repo)).ShouldBe(batch.Length);
        row.PullRequests.Any(p => p.Number == 2).ShouldBe(batch.Contains(long1[1]));
    }

    [Fact]
    public async Task APullRequestMergedWhileTheSearchIndexLagsLeavesTheRowAtTheVeryNextReadAndIsNotBroughtBackByTheHeldRow()
    {
        Clone("SharpAstro", "pilot");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        github.PutPullRequests([Row("SharpAstro/pilot", 1, PullRequestKind.Ready), Row("SharpAstro/pilot", 2, PullRequestKind.Ready)]);
        var watch = Watch(state, github);
        (await watch.RefreshAsync(Ct)).ShouldNotBeNull().PullRequests.Select(p => p.Number).Order().ShouldBe([1, 2]);

        // PR 2 merges, but the search still lists it: GitHub's own state for it says MERGED, which the search answers as Gone.
        github.MergeWithLaggingIndex("SharpAstro/pilot", 2);
        var paced = (await watch.ReadOnPaceAsync(Ct)).ShouldNotBeNull();
        paced.PullRequests.Select(p => p.Number).ShouldBe([1]);
        paced.ReadAt.ShouldBe(state.PullRequests().ShouldNotBeNull().ReadAt);

        var refreshed = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();
        refreshed.PullRequests.Select(p => p.Number).ShouldBe([1]);
        state.PullRequests().ShouldNotBeNull().PullRequests.Select(p => p.Number).ShouldBe([1]);

        // Not brought back by the row held from the first read: another pace read still leaves it out.
        (await watch.ReadOnPaceAsync(Ct)).ShouldNotBeNull().PullRequests.Select(p => p.Number).ShouldBe([1]);
    }

    [Fact]
    public async Task ANodeWhoseClonesAreNotOnGitHubSaysNothing()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();

        (await Watch(state, github).RefreshAsync(Ct)).ShouldBeNull();

        state.PullRequests().ShouldBeNull();
        github.Searches.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheWatchReadsAtOnceAgainEveryMinuteAndNotBeforeAndARefreshReadsWithoutWaitingForTheMinute()
    {
        Clone("SharpAstro", "pilot");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        github.PutPullRequest(Row("SharpAstro/pilot", 1, PullRequestKind.Ready));
        var time = new TimerTime(Noon);
        var watch = Watch(state, github, time);
        watch.Interval.ShouldBe(TimeSpan.FromSeconds(60));

        await watch.StartAsync(Ct);
        try
        {
            await Until(() => github.Searches.Count == 1 && time.Waiting == 1);
            state.PullRequests().ShouldNotBeNull().ReadAt.ShouldBe(Noon);

            time.Advance(TimeSpan.FromSeconds(59));
            await Task.Delay(50, Ct);
            github.Searches.Count.ShouldBe(1);

            github.PullRequestsOnGitHub.Clear(); github.PutPullRequest(Row("SharpAstro/pilot", 1, PullRequestKind.Behind));
            time.Advance(TimeSpan.FromSeconds(1));
            await Until(() => github.Searches.Count == 2 && time.Waiting == 1);
            state.PullRequests().ShouldNotBeNull().PullRequests.Single().Kind.ShouldBe(PullRequestKind.Behind);
            state.PullRequests().ShouldNotBeNull().ReadAt.ShouldBe(Noon.AddSeconds(60));

            // Refresh: now, with no time passed.
            github.PullRequestsOnGitHub.Clear(); github.PutPullRequests([Row("SharpAstro/pilot", 1, PullRequestKind.Ready), Row("SharpAstro/pilot", 2, PullRequestKind.Draft)]);
            var row = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();
            github.Searches.Count.ShouldBe(3);
            row.PullRequests.Length.ShouldBe(2);
            state.PullRequests().ShouldNotBeNull().PullRequests.Length.ShouldBe(2);
        }
        finally
        {
            await watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ARefreshAskedWhileAnotherRunsGetsThatOnesAnswer()
    {
        Clone("SharpAstro", "pilot");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        var held = github.HoldSearches();
        var watch = Watch(state, github);

        var first = watch.RefreshAsync(Ct);
        var second = watch.RefreshAsync(Ct);
        held.SetResult();

        (await first).ShouldBeSameAs(await second);
        github.Searches.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ThePullRequestsRefreshCommandReadsThroughARealNodeAndPilotPrsPrintsTheRowGroupedByRepo()
    {
        var pilot = Clone("SharpAstro", "pilot");
        // An in-memory git: the node's RepoWatch first read can run after the flight is put and then reads git in every .git folder under the flight's parent (#1022).
        await using var node = await NodeHarness.StartAsync(Ct, git: FakeRepoGit.Empty(_root));
        node.State.PutFlight(new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = pilot, Issue = 1, Branch = "flight/pil1", Worktree = Path.Combine(pilot, ".claude", "worktrees", "pil1"),
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        node.GitHub.PutPullRequests(
        [
            Row("SharpAstro/pilot", 7, PullRequestKind.Ready) with { Head = "flight/pil1", Author = "sebgod", Review = PullRequestReview.Passed },
            Row("SharpAstro/pilot", 8, PullRequestKind.Draft),
        ]);

        var result = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.RefreshPullRequests, Target = Verbs.NodeTarget, Who = "test" }, Ct)).Response.ShouldNotBeNull();

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("2");
        var output = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "prs", "--output-format", "plain"], _root, output, new StringWriter(), Ct)).ShouldBe(0);
        output.ToString().ShouldContain("2 open · 1 ready");
        output.ToString().ShouldContain("SharpAstro/pilot  2");
        output.ToString().ShouldContain("#7 PR 7  Ready  PIL1  sebgod  review passed");

        var needsMe = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "prs", "--needs-me", "--output-format", "plain"], _root, needsMe, new StringWriter(), Ct)).ShouldBe(0);
        needsMe.ToString().ShouldContain("#7 PR 7");
        needsMe.ToString().ShouldNotContain("#8 PR 8");
    }

    // ---- scope: only the repos pilot works in (#429)

    private static PrReviewRow Review(string repo, int number) => new()
    {
        Repo = repo, Number = number, Url = $"https://github.com/{repo}/pull/{number}", Base = "main", Head = "4f2c9a01d6e8",
        ClonePath = "/r", Worktree = $"/r/.claude/worktrees/review-{number}", Reviewer = $"review-{number}",
        State = PrReviewState.Reviewing, StartedAt = Noon,
    };

    [Fact]
    public async Task OnlyTheTrackedReposAreSearchedTheClonesAndTheReposOfFlightsAndPrReviewsAndNeverAnOrg()
    {
        var pilot = Clone("SharpAstro", "pilot");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        // A review of a PR in a repo that is not cloned here: tracked all the same.
        state.PutPrReview(Review("acme/widget", 7));
        var github = new FakeGitHub();
        // GitHub holds PRs of other repos of the same orgs, which an org-wide search would have read.
        github.PutPullRequests([Row("SharpAstro/pilot", 1, PullRequestKind.Ready), Row("acme/widget", 7, PullRequestKind.Ready), Row("SharpAstro/never-cloned", 2, PullRequestKind.Ready), Row("acme/other", 3, PullRequestKind.Ready)]);

        var row = (await Watch(state, github).RefreshAsync(Ct)).ShouldNotBeNull();

        var search = github.Searches.Single();
        search.ShouldBe(["SharpAstro/pilot", "acme/widget"], ignoreOrder: true);
        PullRequestSearch.QueryFor(search).ShouldNotContain("org:");
        PullRequestSearch.QueryFor(search).ShouldStartWith("is:pr is:open repo:");
        row.PullRequests.Select(p => p.Repo).Order().ToArray().ShouldBe(new[] { "SharpAstro/pilot", "acme/widget" }.Order().ToArray());
        row.Orgs.ShouldBe(["acme", "SharpAstro"]);

        // A flight's repo is tracked whether or not it is in the catalog, and a repo is tracked once however it came to be.
        var flight = new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = pilot, Issue = 1, Branch = "flight/pil1", Worktree = Path.Combine(pilot, ".claude", "worktrees", "pil1"),
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        };
        PullRequestWatch.TrackedRepos([flight], [Review("sharpastro/PILOT", 3), Review("acme/widget", 7)], [])
            .ShouldBe(["acme/widget", "SharpAstro/pilot"]);
        PullRequestWatch.TrackedRepos([flight], [], []).ShouldBe(["SharpAstro/pilot"]);
    }

    [Fact]
    public void ReposAreBatchedIntoRepoQualifiersAndSplitWhereAQueryWouldPassTheLimit()
    {
        PullRequestSearch.MaxQueryLength.ShouldBe(256);
        PullRequestSearch.QueryFor(["a/b", "c/d"]).ShouldBe("is:pr is:open repo:a/b repo:c/d");
        PullRequestSearch.Batches([]).ShouldBeEmpty();
        Show(PullRequestSearch.Batches(["a/b", "c/d", "A/B"])).ShouldBe("a/b,c/d");

        var repos = Enumerable.Range(0, 40).Select(i => $"SharpAstro/repo-number-{i:00}").ToArray();
        var batches = PullRequestSearch.Batches(repos);

        batches.Length.ShouldBeGreaterThan(1);
        // Every repo is in exactly one batch, in order, and no batch makes a query past the limit.
        batches.SelectMany(b => b).ShouldBe(repos);
        batches.ShouldAllBe(b => PullRequestSearch.QueryFor(b).Length <= PullRequestSearch.MaxQueryLength);
        batches.ShouldAllBe(b => PullRequestSearch.ClosedQueryFor(b, Noon).Length <= PullRequestSearch.MaxQueryLength);
        // As full as can be: the next batch's first repo would not have fitted in the batch before it.
        for (var i = 1; i < batches.Length; i++)
        {
            PullRequestSearch.ClosedQueryFor(batches[i - 1].Append(batches[i][0]), Noon).Length.ShouldBeGreaterThan(PullRequestSearch.MaxQueryLength);
        }

        // A query of exactly 256 characters fits; one more does not.
        // Both query texts are counted, so the closed one, whose head is longer, sets the room.
        var head = PullRequestSearch.ClosedQueryFor([], Noon).Length;
        string Of(int length) => "o/" + new string('x', length - 2);
        var room = PullRequestSearch.MaxQueryLength - head - 2 * " repo:".Length;
        PullRequestSearch.Batches([Of(100), Of(room - 100)]).Length.ShouldBe(1);
        PullRequestSearch.ClosedQueryFor([Of(100), Of(room - 100)], Noon).Length.ShouldBe(256);
        PullRequestSearch.Batches([Of(100), Of(room - 100 + 1)]).Length.ShouldBe(2);
        // A repo too long for a query alone is still searched, alone.
        Show(PullRequestSearch.Batches([Of(300), "a/b"])).ShouldBe($"{Of(300)} {"a/b"}");
    }

    [Fact]
    public void TheClosedQueryAsksForPrsClosedSinceTheUtcDateOfTheBound()
    {
        // 23:30 at UTC-5 is 04:30 UTC the next day: the date is the UTC one.
        var since = new DateTimeOffset(2026, 12, 6, 23, 30, 0, TimeSpan.FromHours(-5));

        PullRequestSearch.ClosedQueryFor(["a/b", "c/d"], since).ShouldBe("is:pr closed:>=2026-12-07 repo:a/b repo:c/d");
        PullRequestSearch.Query.ShouldContain("closed:search(query:$c");
    }

    // The recorded answer of the two-search query (gh api graphql, 2026-12-13): the closed nodes are real, their states set here where a case needs another.
    private static JsonNode ClosedAnswer(Action<JsonArray>? change = null)
    {
        var root = JsonNode.Parse(Recorded("closed-search")).ShouldNotBeNull();
        change?.Invoke(root["data"].ShouldNotBeNull()["closed"].ShouldNotBeNull()["nodes"].ShouldNotBeNull().AsArray());
        return root;
    }

    [Fact]
    public void TheRecordedAnswerParsesIntoOpenRowsAndClosedEntriesWithTheirStates()
    {
        var page = PullRequestSearch.Parse(Recorded("closed-search"));

        page.Cost.ShouldBe(1);
        page.PullRequests.ShouldBeEmpty();
        page.Closed.Length.ShouldBe(64);
        page.Closed.ShouldAllBe(c => c.State == "merged" && c.ClosedAt != null && c.Url.StartsWith("https://github.com/SharpAstro/", StringComparison.Ordinal));
        page.Closed.Select(c => c.Repo).Distinct().Order().ShouldBe(["SharpAstro/DIR.Lib", "SharpAstro/pilot"]);
        page.Closed[0].Head.ShouldNotBeNullOrEmpty();
        page.ClosedNext.ShouldBeNull();
    }

    [Fact]
    public void AClosedNodeIsClosedWhenItsStateIsClosedAndSkippedWhenItIsOpenAgain()
    {
        var answer = ClosedAnswer(nodes =>
        {
            nodes[0].ShouldNotBeNull()["state"] = "CLOSED";
            nodes[0].ShouldNotBeNull()["mergedAt"] = null;
            nodes[1].ShouldNotBeNull()["state"] = "OPEN";
        });
        var recorded = PullRequestSearch.Parse(Recorded("closed-search"));

        var page = PullRequestSearch.Parse(answer.ToJsonString());

        page.Closed.Length.ShouldBe(63);
        page.Closed[0].Number.ShouldBe(recorded.Closed[0].Number);
        page.Closed[0].State.ShouldBe("closed");
        page.Closed.ShouldNotContain(c => c.Number == recorded.Closed[1].Number);
    }

    [Fact]
    public void AnAnswerWithNoClosedSearchReadsAsNoClosedPrsAndAClosedOnlyPageReadsWithNoOpenSearch()
    {
        var withoutClosed = JsonNode.Parse(Recorded("closed-search")).ShouldNotBeNull();
        withoutClosed["data"].ShouldNotBeNull().AsObject().Remove("closed");
        PullRequestSearch.Parse(withoutClosed.ToJsonString()).Closed.ShouldBeEmpty();

        var closedOnly = JsonNode.Parse(Recorded("closed-search")).ShouldNotBeNull();
        closedOnly["data"].ShouldNotBeNull().AsObject().Remove("search");
        closedOnly["data"].ShouldNotBeNull()["closed"].ShouldNotBeNull()["pageInfo"].ShouldNotBeNull()["hasNextPage"] = true;
        var page = PullRequestSearch.Parse(closedOnly.ToJsonString());

        page.PullRequests.ShouldBeEmpty();
        page.Closed.Length.ShouldBe(64);
        page.ClosedNext.ShouldBe("Y3Vyc29yOjY0");
        page.Next.ShouldBeNull();
    }

    // ---- the real request: GhCli.OpenPullRequestsInAsync on a Runner that answers canned pages

    private static readonly DateTimeOffset ClosedSince = new(2026, 12, 6, 15, 30, 0, TimeSpan.Zero);

    // One canned page: the recorded answer with the open search's and the closed search's paging and the call's cost edited in.
    private static string Page(string? openNext, string? closedNext, int cost, bool withOpen = true, bool withClosed = true)
    {
        var node = JsonNode.Parse(Recorded("closed-search")).ShouldNotBeNull();
        var data = node["data"].ShouldNotBeNull().AsObject();
        data["rateLimit"].ShouldNotBeNull()["cost"] = cost;
        data["search"].ShouldNotBeNull()["pageInfo"].ShouldNotBeNull()["hasNextPage"] = openNext is not null;
        data["search"].ShouldNotBeNull()["pageInfo"].ShouldNotBeNull()["endCursor"] = openNext;
        data["closed"].ShouldNotBeNull()["pageInfo"].ShouldNotBeNull()["hasNextPage"] = closedNext is not null;
        data["closed"].ShouldNotBeNull()["pageInfo"].ShouldNotBeNull()["endCursor"] = closedNext;
        if (!withOpen)
        {
            data.Remove("search");
        }
        if (!withClosed)
        {
            data.Remove("closed");
        }
        return node.ToJsonString();
    }

    private static async Task<(PullRequestSearch.Read Read, List<IReadOnlyList<string>> Calls)> ReadThroughGhAsync(params string[] answers)
    {
        var calls = new List<IReadOnlyList<string>>();
        var gh = new GhCli
        {
            Runner = (args, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult((0, answers[calls.Count - 1], ""));
            },
            Delay = (_, _) => Task.CompletedTask,
        };
        var read = await gh.OpenPullRequestsInAsync(["SharpAstro/pilot"], ClosedSince, TestContext.Current.CancellationToken);
        return (read, calls);
    }

    private static string? Arg(IReadOnlyList<string> call, string name)
    {
        var prefix = name + "=";
        return call.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
    }

    [Fact]
    public async Task TheFirstCallAsksBothSearchesWithTheClosedSinceDateAndNoCursor()
    {
        var (read, calls) = await ReadThroughGhAsync(Page(null, null, 1));

        var call = calls.ShouldHaveSingleItem();
        Arg(call, "c").ShouldBe("is:pr closed:>=2026-12-06 repo:SharpAstro/pilot");
        Arg(call, "withOpen").ShouldBe("true");
        Arg(call, "withClosed").ShouldBe("true");
        Arg(call, "after").ShouldBeNull();
        Arg(call, "closedAfter").ShouldBeNull();
        read.Closed.Length.ShouldBe(64);
        read.Cost.ShouldBe(1);
        read.ClosedCost.ShouldBe(0);
    }

    [Fact]
    public async Task OpenDoneAndClosedWithAnotherPageAsksOnlyTheClosedSearchByItsCursorAndCountsOnlyThatCall()
    {
        var (read, calls) = await ReadThroughGhAsync(Page(null, "CUR-C", 1), Page(null, null, 5, withOpen: false));

        calls.Count.ShouldBe(2);
        Arg(calls[1], "withOpen").ShouldBe("false");
        Arg(calls[1], "withClosed").ShouldBe("true");
        Arg(calls[1], "closedAfter").ShouldBe("CUR-C");
        Arg(calls[1], "after").ShouldBeNull();
        read.Closed.Length.ShouldBe(128);
        read.Cost.ShouldBe(6);
        read.ClosedCost.ShouldBe(5);
    }

    [Fact]
    public async Task BothWithPagesAsksBothAgainEachByItsOwnCursor()
    {
        var (read, calls) = await ReadThroughGhAsync(Page("CUR-O", "CUR-C", 1), Page(null, null, 2));

        calls.Count.ShouldBe(2);
        Arg(calls[1], "withOpen").ShouldBe("true");
        Arg(calls[1], "withClosed").ShouldBe("true");
        Arg(calls[1], "after").ShouldBe("CUR-O");
        Arg(calls[1], "closedAfter").ShouldBe("CUR-C");
        read.Closed.Length.ShouldBe(128);
        read.ClosedCost.ShouldBe(0);
    }

    [Fact]
    public async Task ClosedDoneAndOpenWithPagesAsksOnlyTheOpenSearchAndAddsNoClosedCost()
    {
        var (read, calls) = await ReadThroughGhAsync(Page("CUR-O", null, 1), Page(null, null, 1, withClosed: false));

        calls.Count.ShouldBe(2);
        Arg(calls[1], "withOpen").ShouldBe("true");
        Arg(calls[1], "withClosed").ShouldBe("false");
        Arg(calls[1], "after").ShouldBe("CUR-O");
        Arg(calls[1], "closedAfter").ShouldBeNull();
        read.Closed.Length.ShouldBe(64);
        read.Cost.ShouldBe(2);
        read.ClosedCost.ShouldBe(0);
    }

    [Fact]
    public void TheQueryHasIncludeSwitchesForEachSearch()
    {
        PullRequestSearch.Query.ShouldContain("closed:search(query:$c,type:ISSUE,first:100,after:$closedAfter)@include(if:$withClosed)");
        PullRequestSearch.Query.ShouldContain("search(query:$q,type:ISSUE,first:30,after:$after)@include(if:$withOpen)");
    }

    private static ClosedPullRequest Closed(string repo, int number, DateTimeOffset at, string state = "merged") =>
        new(repo, number, $"https://github.com/{repo}/pull/{number}", $"head-{number}", state, at);

    private static PullRequestsRow RowOf(DateTimeOffset readAt, PullRequestRow[]? prs = null, ClosedPullRequest[]? closed = null) =>
        new() { ReadAt = readAt, PullRequests = prs ?? [], Closed = closed ?? [] };

    [Fact]
    public void MergeUnionsTheClosedPrsByUrlTheNewestReadWinning()
    {
        var older = RowOf(Noon.AddMinutes(-5), closed: [Closed("a/b", 1, Noon.AddDays(-1)), Closed("a/b", 2, Noon.AddDays(-2))]);
        var newer = RowOf(Noon, closed: [Closed("a/b", 2, Noon.AddDays(-2), "closed"), Closed("c/d", 3, Noon.AddDays(-3))]);

        var merged = PullRequestsRow.Merge([older, newer]).ShouldNotBeNull();

        merged.Closed.Select(c => (c.Number, c.State)).Order().ShouldBe([(1, "merged"), (2, "closed"), (3, "merged")]);
    }

    [Fact]
    public void TheSummaryAndGroupsAndOrgCountsIgnoreClosedPrs()
    {
        var open = PullRequestSearch.Parse(Recorded("ready")).PullRequests.Single();
        var row = RowOf(Noon, [open], [Closed(open.Repo, 900, Noon.AddDays(-1)), Closed("x/y", 901, Noon.AddDays(-1), "closed")]);

        row.Summary().ShouldBe(RowOf(Noon, [open]).Summary());
        row.Groups().Select(g => g.Repo).ShouldBe([open.Repo]);
        row.Groups().Single().PullRequests.ShouldBe([open]);
        row.OrgGroups().SelectMany(o => o.Repos).Select(r => r.Repo).ShouldBe([open.Repo]);
    }

    private static string Show(string[][] batches) => string.Join(" ", batches.Select(b => string.Join(",", b)));

    [Fact]
    public async Task TheWatchSplitsManyReposIntoSearchesThatEachStayWithinTheQueryLimit()
    {
        var repos = Enumerable.Range(0, 23).Select(i => $"SharpAstro/clone-{i:00}").ToArray();
        foreach (var repo in repos)
        {
            Clone("SharpAstro", repo.Split('/')[1]);
        }
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        github.PutPullRequests(repos.Select((r, i) => Row(r, i + 1, PullRequestKind.Ready)));

        var row = (await Watch(state, github).RefreshAsync(Ct)).ShouldNotBeNull();

        github.Searches.Count.ShouldBeGreaterThan(1);
        github.Searches.ShouldAllBe(s => PullRequestSearch.QueryFor(s).Length <= PullRequestSearch.MaxQueryLength);
        github.Searches.SelectMany(s => s).Order().ToArray().ShouldBe(repos);
        row.PullRequests.Length.ShouldBe(23);
    }

    [Fact]
    public async Task ARepoThatIsNoLongerTrackedLeavesTheRowEvenWhenItsSearchFailsAndItsHeldPullRequestsAreNotKept()
    {
        Clone("SharpAstro", "pilot");
        var mercury = Clone("sebgod", "mercury");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        github.PutPullRequests([Row("SharpAstro/pilot", 1, PullRequestKind.Ready), Row("sebgod/mercury", 2, PullRequestKind.Ready)]);
        var watch = Watch(state, github);
        (await watch.RefreshAsync(Ct)).ShouldNotBeNull().PullRequests.Length.ShouldBe(2);

        // The clone goes: its repo is tracked no more, and the PR GitHub still holds is not in the row.
        TestDirs.DeleteTree(mercury);
        var row = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();

        row.PullRequests.Select(p => p.Repo).ShouldBe(["SharpAstro/pilot"]);
        row.Orgs.ShouldBe(["SharpAstro"]);
        // Nor are its held PRs kept when what is left cannot be read: only the tracked repo's stand.
        github.PutPullRequest(Row("sebgod/mercury", 2, PullRequestKind.Ready));
        github.SearchFail.Add("SharpAstro/pilot");
        var failed = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();
        failed.PullRequests.Select(p => p.Repo).ShouldBe(["SharpAstro/pilot"]);
        failed.Errors.Single().Org.ShouldBe("SharpAstro");
    }

    [Fact]
    public async Task TheRowCarriesTheGraphQlPointsTheReadCostAndWhatIsLeftAndTheLogLineSaysSo()
    {
        Clone("SharpAstro", "pilot");
        Clone("sebgod", "mercury");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub { SearchCost = 4, SearchRemaining = 4321 };
        github.PutPullRequest(Row("SharpAstro/pilot", 1, PullRequestKind.Ready));
        var log = new StringWriter();
        var watch = Watch(state, github);
        watch.Error = log;

        var row = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();

        // One search of both repos: its cost, and the points GitHub says are left.
        (row.Cost, row.RateRemaining, row.Note).ShouldBe((4, 4321, null));
        log.ToString().ShouldContain("2 read here in 1 search, 4 GraphQL points, 4321 left");
        // The cost of several searches is summed.
        github.SearchCost = 5;
        foreach (var i in Enumerable.Range(0, 20))
        {
            Clone("SharpAstro", $"another-clone-{i:00}");
        }
        // Each new clone flown in, so it is tracked (Watch marks the clones made so far).
        var more = (await Watch(state, github).RefreshAsync(Ct)).ShouldNotBeNull();
        github.Searches.Count.ShouldBeGreaterThan(2);
        more.Cost.ShouldBe(5 * (github.Searches.Count - 1));
        // And merging several nodes' rows adds their reads up.
        PullRequestsRow.Merge([row, more with { ReadAt = row.ReadAt.AddSeconds(1) }]).ShouldNotBeNull().Cost.ShouldBe(row.Cost + more.Cost);
    }

    [Fact]
    public async Task ARateLimitedReadKeepsTheHeldPullRequestsSaysSoOnTheRowAndTheNextReadsWaitForTheReset()
    {
        Clone("SharpAstro", "pilot");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        github.PutPullRequest(Row("SharpAstro/pilot", 1, PullRequestKind.Ready));
        var time = new TimerTime(Noon);
        var watch = Watch(state, github, time);
        (await watch.RefreshAsync(Ct)).ShouldNotBeNull().Note.ShouldBeNull();

        var reset = Noon.AddMinutes(30);
        github.RateLimited = (true, reset);
        github.PullRequestsOnGitHub.Clear();
        time.Advance(TimeSpan.FromMinutes(1));
        var limited = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();

        github.Searches.Count.ShouldBe(2);
        limited.Note.ShouldBe("Rate-limited by GitHub until 12:30 UTC: showing what was last read, reading again then");
        limited.PullRequests.Select(p => p.Number).ShouldBe([1]);
        limited.RateRemaining.ShouldBe(0);
        limited.Errors.ShouldBeEmpty();
        state.PullRequests().ShouldNotBeNull().Note.ShouldBe(limited.Note);

        // Until the reset, a read (or a refresh asked for) asks GitHub nothing and shows the same PRs, as old as they were.
        github.RateLimited = (false, null);
        time.Advance(TimeSpan.FromMinutes(20));
        var waiting = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();
        github.Searches.Count.ShouldBe(2);
        (waiting.Note, waiting.Cost, waiting.ReadAt).ShouldBe((limited.Note, 0, limited.ReadAt));
        waiting.PullRequests.Select(p => p.Number).ShouldBe([1]);

        // At the reset it reads again, and the note goes.
        time.Advance(TimeSpan.FromMinutes(8) + TimeSpan.FromSeconds(59));
        (await watch.RefreshAsync(Ct)).ShouldNotBeNull().Note.ShouldNotBeNull();
        github.Searches.Count.ShouldBe(2);
        time.Advance(TimeSpan.FromSeconds(1));
        var again = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();
        github.Searches.Count.ShouldBe(3);
        again.Note.ShouldBeNull();
        again.PullRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARateLimitStopsTheLoopReadingEveryMinuteUntilTheResetAndAnUnknownResetIsWaitedOutForAWhile()
    {
        Clone("SharpAstro", "pilot");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        github.PutPullRequest(Row("SharpAstro/pilot", 1, PullRequestKind.Ready));
        var time = new TimerTime(Noon);
        var watch = Watch(state, github, time);

        await watch.StartAsync(Ct);
        try
        {
            await Until(() => github.Searches.Count == 1 && time.Waiting == 1);
            github.RateLimited = (true, Noon.AddMinutes(31));
            time.Advance(TimeSpan.FromSeconds(60));
            await Until(() => github.Searches.Count == 2 && time.Waiting == 1);
            github.RateLimited = (false, null);

            // Not every minute: nothing is read for the half hour the limit holds.
            time.Advance(TimeSpan.FromMinutes(29));
            await Task.Delay(50, Ct);
            github.Searches.Count.ShouldBe(2);
            time.Advance(TimeSpan.FromMinutes(1));
            await Until(() => github.Searches.Count == 3 && time.Waiting == 1);
            state.PullRequests().ShouldNotBeNull().Note.ShouldBeNull();
        }
        finally
        {
            await watch.StopAsync(CancellationToken.None);
        }

        // gh could not say when: the watch waits a fixed while, not a minute.
        var unknown = new FakeGitHub { RateLimited = (true, null) };
        var state2 = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var time2 = new TimerTime(Noon);
        var limited = (await Watch(state2, unknown, time2).RefreshAsync(Ct)).ShouldNotBeNull();
        limited.Note.ShouldBe($"Rate-limited by GitHub until {Noon.Add(PullRequestWatch.UnknownReset):HH:mm} UTC: showing what was last read, reading again then");
    }

    [Fact]
    public void TheCostAndTheRateLimitAreReadFromGitHubsAnswerAndAnErrorOfTheRateLimitSaysSo()
    {
        const string answer = """
            {"data":{"rateLimit":{"cost":3,"remaining":4990,"resetAt":"2026-10-28T13:00:00Z"},
            "search":{"issueCount":0,"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[]}}}
            """;

        var page = PullRequestSearch.Parse(answer);

        (page.Cost, page.Remaining, page.ResetAt).ShouldBe((3, 4990, new DateTimeOffset(2026, 10, 28, 13, 0, 0, TimeSpan.Zero)));
        PullRequestSearch.Query.ShouldContain("rateLimit{cost remaining resetAt}");
        // The cost of reading each PR's own state: GitHub prices a query by its connections' requests, and `state` is a scalar beside
        // `number`, so it adds no connection. The query's connections are exactly the ones it had before the field, so a page costs
        // what it cost (the live number is the controller's to read from rateLimit; this holds the shape that sets it).
        PullRequestSearch.Query.ShouldContain("number state title");
        System.Text.RegularExpressions.Regex.Matches(PullRequestSearch.Query, @"(\w+)\([^)]*?(?:first|last):(\d+)").Select(m => $"{m.Groups[1].Value}:{m.Groups[2].Value}")
            .ShouldBe(["search:100", "search:30", "labels:20", "commits:1", "contexts:100"]);
        // An answer with none says nothing of it.
        PullRequestSearch.Parse(Recorded("empty-node")).Cost.ShouldBe(0);
        Should.Throw<RateLimitedException>(() => PullRequestSearch.Parse(Recorded("errors"))).Message.ShouldContain("API rate limit exceeded");
    }

    private static async Task Until(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(until, "the watch did not get there");
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public void TrackedReposNamesARepoWhoseFlightsAreAllArchived()
    {
        var pilot = Path.Combine(Path.GetTempPath(), "p2t-" + Guid.NewGuid().ToString("N")[..8], "pilot");
        try
        {
            Directory.CreateDirectory(Path.Combine(pilot, ".git"));
            File.WriteAllText(Path.Combine(pilot, ".git", "config"), "[remote \"origin\"]\n\turl = https://github.com/SharpAstro/pilot.git\n");

            PullRequestWatch.TrackedRepos([], [], [pilot]).ShouldBe(["SharpAstro/pilot"]);
        }
        finally
        {
            TestDirs.DeleteTree(Path.GetDirectoryName(pilot).ShouldNotBeNull());
        }
    }
}
