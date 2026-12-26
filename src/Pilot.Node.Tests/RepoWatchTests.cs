using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A repo look sweeps this node's label off an open issue no flight of this node is on (#322).</summary>
public sealed class RepoWatchTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        TestDirs.DeleteTree(_root);
    }

    private string Clone(string name = "tianwen")
    {
        var git = Directory.CreateDirectory(Path.Combine(_root, name, ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), $"[remote \"origin\"]\n\turl = https://github.com/SharpAstro/{name}.git\n");
        // A repo pilot works in, so the read asks GitHub of it whether or not a flight is there (RepoCatalog.Tracked).
        File.WriteAllText(Path.Combine(_root, name, RepoCatalog.MarkerFile), "# PILOT.md\n");
        return Path.Combine(_root, name);
    }

    private static FlightRow Flight(string repoPath, int issue, FlightState state) => new()
    {
        Code = $"TIA{issue}", Repo = "tianwen", RepoPath = repoPath, Issue = issue, Branch = $"flight/tia{issue}",
        Worktree = Path.Combine(repoPath, ".claude", "worktrees", $"tia{issue}"), Base = "origin/main", State = state, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private Task<RepoStatus[]> Look(string repoPath, FakeGitHub github, params FlightRow[] flights)
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        foreach (var flight in flights)
        {
            state.PutFlight(flight);
        }
        var watch = new RepoWatch(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), new Planes(new GitCli()), github, TimeProvider.System)
        {
            IssuesOff = new(TimeProvider.System),
            Machine = "DE1",
            Parallelism = 1,
        };
        return watch.RefreshAsync(Ct);
    }

    /// <summary>
    /// A repo with no flight of this node in the air is read on GitHub every third pass, not every pass (#1503: every node read every
    /// repo's GitHub half each pass, and the account's GraphQL hour ran out); an explicit refresh reads it whatever, and a repo this node
    /// flies in is read every pass. Slow: the git half runs real git on the clone.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARepoWithNoFlightHereInTheAirIsReadOnGitHubEveryThirdPassAndOneItFliesInEveryPass()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        var clock = new PrFixClock();
        clock.Freeze();
        var state = new NodeState(new InMemoryJournal(), clock);
        state.PutFlight(Flight(repo, 4, FlightState.Landed));
        var watch = new RepoWatch(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), new Planes(new GitCli()), github, clock)
        {
            IssuesOff = new(clock),
            Machine = "DE1",
            Parallelism = 1,
        };
        async Task Pass()
        {
            await watch.RefreshAsync(Ct);
            // A pass that lasts two minutes: the cadence is passes, not minutes, so it is still every third.
            clock.Advance(watch.Interval + TimeSpan.FromMinutes(2));
        }

        for (var i = 0; i < 6; i++)
        {
            await Pass();
        }
        // Pass 0 reads (nothing kept), then the repo is read on its own phase of the cycle (#1503); the rest keep the last read.
        var phase = RepoWatch.PhaseOf("SharpAstro/tianwen", watch.QuietPasses);
        var reads = Enumerable.Range(0, 6).Count(i => i == 0 || i % watch.QuietPasses == phase);
        github.OpenPrCalls.ShouldBe(reads, "pass 1 reads GitHub, then the passes on the repo's phase; the others keep the last read");

        await watch.RefreshAsync(Ct, strict: true);
        github.OpenPrCalls.ShouldBe(reads + 1, "an explicit refresh reads it");

        state.PutFlight(Flight(repo, 5, FlightState.Flying));
        await Pass();
        await Pass();
        github.OpenPrCalls.ShouldBe(reads + 3, "a flight of this node in the air has it read every pass");
    }

    private (RepoWatch Watch, PrFixClock Clock, NodeState State) Quiet(FakeGitHub github)
    {
        var clock = new PrFixClock();
        clock.Freeze();
        var state = new NodeState(new InMemoryJournal(), clock);
        var watch = new RepoWatch(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), new Planes(new GitCli()), github, clock)
        {
            IssuesOff = new(clock),
            Machine = "DE1",
            Parallelism = 1,
        };
        return (watch, clock, state);
    }

    // The watch's read of a repo as the node holds it (PullRequestWatch's): one PR row each, stamped read `age` ago by `by`.
    private static void PutRead(NodeState state, TimeProvider clock, TimeSpan age, string by, params PullRequestRow[] rows) =>
        state.PutPullRequests(new PullRequestsRow
        {
            ReadAt = clock.GetUtcNow() - age,
            PullRequests = rows,
            RepoReads = [new PullRequestRepoRead("sharpastro/TIANWEN", clock.GetUtcNow() - age, by)],
        });

    private static PullRequestRow HeldRow(int number, string head, params string[] labels) => new()
    {
        Repo = "SharpAstro/tianwen", Number = number, Title = $"PR {number}", Url = $"https://github.com/SharpAstro/tianwen/pull/{number}", Head = head,
        Kind = PullRequestKind.Ready, Label = "Ready", Labels = labels,
    };

    /// <summary>A fresh read of the watch gives the PRs with no gh call, over full and quiet passes, the same PRs gh's list gives (#1810).</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFreshReadOfThePullRequestWatchGivesTheSamePrsAsGhsListWithNoGhCall()
    {
        var repo = Clone();
        var viaGh = new FakeGitHub();
        viaGh.OpenPrs[repo] = [GhAnswers.OpenPullRequest(number: 11, title: "PR 11", head: "feat/other", url: "https://github.com/SharpAstro/tianwen/pull/11", labels: ["pilot: x"])];
        var (gh, _, _) = Quiet(viaGh);
        var listed = (await gh.RefreshAsync(Ct)).Single().PullRequests;

        var held = new FakeGitHub();
        var (watch, clock, state) = Quiet(held);
        PutRead(state, clock, TimeSpan.FromMinutes(1), "LAPTOP", HeldRow(11, "feat/other", "pilot: x"));
        for (var i = 0; i < 3; i++)
        {
            var given = (await watch.RefreshAsync(Ct)).Single().PullRequests;
            // Field by field: the records hold their labels in an array, which equals by reference.
            given.Select(p => (p.Number, p.Title, p.Head, p.Url, p.Draft, p.Checks, p.Flight, Labels: string.Join('|', p.Labels)))
                .ShouldBe(listed.Select(p => (p.Number, p.Title, p.Head, p.Url, p.Draft, p.Checks, p.Flight, Labels: string.Join('|', p.Labels))), $"pass {i + 1}");
            clock.Advance(watch.Interval);
            // The read is renewed as the watch would, so the cap of a kept read is not what is under test.
            PutRead(state, clock, TimeSpan.FromMinutes(1), "LAPTOP", HeldRow(11, "feat/other", "pilot: x"));
        }
        held.OpenPrCalls.ShouldBe(0);
        // A read a few seconds old (within RefreshFresh) is taken by an explicit refresh; one a minute old is not (#914).
        PutRead(state, clock, TimeSpan.FromSeconds(2), "LAPTOP", HeldRow(11, "feat/other", "pilot: x"));
        await watch.RefreshAsync(Ct, strict: true);
        held.OpenPrCalls.ShouldBe(0, "an explicit refresh takes a read a few seconds old");
        PutRead(state, clock, TimeSpan.FromMinutes(1), "LAPTOP", HeldRow(11, "feat/other", "pilot: x"));
        await watch.RefreshAsync(Ct, strict: true);
        held.OpenPrCalls.ShouldBe(1, "an explicit refresh lists a read older than RefreshFresh live");
    }

    /// <summary>A read of the repo older than its bound, or none, is listed with gh as before (#1810).</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AStaleReadOrARepoTheWatchHasNotReadIsListedWithGh()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        github.OpenPrs[repo] = [GhAnswers.OpenPullRequest(number: 11, title: "from gh", head: "feat/other")];
        var (watch, clock, state) = Quiet(github);
        // 3 min x 3 passes x 2 is 18 min: a read 19 min old is too old for a repo no flight flies in.
        PutRead(state, clock, TimeSpan.FromMinutes(19), "DE1", HeldRow(12, "feat/held"));

        (await watch.RefreshAsync(Ct)).Single().PullRequests.Select(p => p.Number).ShouldBe([11]);
        github.OpenPrCalls.ShouldBe(1);

        // A read of another repo only is no read of this one.
        var (other, otherClock, otherState) = Quiet(github);
        otherState.PutPullRequests(new PullRequestsRow { ReadAt = otherClock.GetUtcNow(), RepoReads = [new PullRequestRepoRead("SharpAstro/elsewhere", otherClock.GetUtcNow(), "DE1")] });
        await other.RefreshAsync(Ct);
        github.OpenPrCalls.ShouldBe(2);
    }

    /// <summary>
    /// A read of the same age between the two bounds (10 minutes: past the 4 minutes of a repo a flight flies in, within the 18 of any other) is
    /// listed with gh for the flying repo and taken from the watch's row for the other, so each repo gets its own bound (#1810).
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReadBetweenTheBoundsIsListedWithGhForAFlyingRepoAndTakenForOneNoFlightFliesIn()
    {
        var flying = Clone("tianwen");
        var other = Clone("other");
        var github = new FakeGitHub();
        github.Issues[5] = "flying";
        github.OpenPrs[flying] = [GhAnswers.OpenPullRequest(number: 21, title: "from gh", head: "feat/gh")];
        github.OpenPrs[other] = [GhAnswers.OpenPullRequest(number: 22, title: "from gh", head: "feat/gh-other")];
        var (watch, clock, state) = Quiet(github);
        state.PutFlight(Flight(flying, 5, FlightState.Flying));
        var readAt = clock.GetUtcNow() - TimeSpan.FromMinutes(10);
        state.PutPullRequests(new PullRequestsRow
        {
            ReadAt = readAt,
            PullRequests =
            [
                HeldRow(11, "feat/held"),
                HeldRow(12, "feat/held-other") with { Repo = "SharpAstro/other", Url = "https://github.com/SharpAstro/other/pull/12" },
            ],
            RepoReads = [new PullRequestRepoRead("SharpAstro/other", readAt, "DE1"), new PullRequestRepoRead("SharpAstro/tianwen", readAt, "DE1")],
        });

        var statuses = await watch.RefreshAsync(Ct);

        github.OpenPrCalls.ShouldBe(1, "only the flying repo is listed with gh");
        statuses.Single(r => r.Name == "tianwen").PullRequests.Select(p => p.Number).ShouldBe([21], "the flying repo's bound is 4 minutes");
        statuses.Single(r => r.Name == "other").PullRequests.Select(p => p.Number).ShouldBe([12], "any other repo's bound is 18 minutes");
    }

    /// <summary>A flight's PR whose row already carries this node's label is not labelled again (#1810).</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightsPrWhoseHeldRowCarriesThisNodesLabelGetsNoLabelCall()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        github.Issues[1] = "flying";
        github.SetIssueLabels(1, "pilot node: DE1");
        var (watch, clock, state) = Quiet(github);
        state.PutFlight(Flight(repo, 1, FlightState.Flying));
        PutRead(state, clock, TimeSpan.FromSeconds(30), "DE1", HeldRow(11, "flight/tia1", "pilot node: DE1"));

        var prs = (await watch.RefreshAsync(Ct)).Single().PullRequests;

        prs.Single().Flight.ShouldBe("TIA1");
        github.OpenPrCalls.ShouldBe(0);
        github.IssueLabels.ShouldNotContainKey(11);
    }

    /// <summary>A held row may be another node's read, so the one PR is read before this node's label is put on it.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrThatGitHubShowsWithAnotherNodesLabelGetsNoneFromAHeldRowThatLacksIt()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        github.Issues[1] = "flying";
        github.SetIssueLabels(1, "pilot node: DE1");
        github.SetIssueLabels(11, "pilot node: SE1");
        var (watch, clock, state) = Quiet(github);
        state.PutFlight(Flight(repo, 1, FlightState.Flying));
        PutRead(state, clock, TimeSpan.FromSeconds(30), "DE1", HeldRow(11, "flight/tia1"));

        await watch.RefreshAsync(Ct);

        github.IssueLabels[11].Keys.ShouldBe(["pilot node: SE1"]);
    }

    /// <summary>The passes between two reads give the PRs the last read made, and a read that failed is made again next pass, not kept.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AQuietPassGivesTheKeptPrsAndAReadThatFailedIsNotKept()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        github.OpenPrs[repo] = [GhAnswers.OpenPullRequest(number: 11, title: "someone's", head: "feat/other")];
        var (watch, clock, _) = Quiet(github);

        for (var i = 0; i < 3; i++)
        {
            var pass = await watch.RefreshAsync(Ct);
            pass.Single().PullRequests.Select(p => p.Number).ShouldBe([11], $"pass {i + 1}");
            clock.Advance(watch.Interval);
        }
        // The first pass reads (nothing kept); the repo is read again on its own phase of the cycle (#1503), pass 0 when that is the phase.
        var phase = RepoWatch.PhaseOf("SharpAstro/tianwen", watch.QuietPasses);
        var calls = phase == 0 ? 1 : 2;
        github.OpenPrCalls.ShouldBe(calls);

        // The passes up to the next one on the phase keep the read.
        for (var i = 0; i < phase; i++)
        {
            await watch.RefreshAsync(Ct);
            clock.Advance(watch.Interval);
        }
        github.OpenPrCalls.ShouldBe(calls);

        // The pass on the phase reads, and fails: nothing is kept of it, so the next one reads again.
        github.OpenPrsFail.Add(repo);
        await watch.RefreshAsync(Ct);
        clock.Advance(watch.Interval);
        github.OpenPrCalls.ShouldBe(calls + 1);
        github.OpenPrsFail.Clear();
        (await watch.RefreshAsync(Ct)).Single().PullRequests.Select(p => p.Number).ShouldBe([11]);
        github.OpenPrCalls.ShouldBe(calls + 2, "the failed read was not kept");
    }

    /// <summary>A stretched pace cannot leave a read older than the cap, and a repo that is untracked and tracked again is read at once.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AKeptReadIsNotServedPastItsCapOrAfterTheRepoWasUntracked()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        var (watch, clock, _) = Quiet(github);

        await watch.RefreshAsync(Ct);
        clock.Advance(watch.Interval * 7);
        await watch.RefreshAsync(Ct);
        github.OpenPrCalls.ShouldBe(2, "a read over the cap is made again at the second pass");

        var marker = Path.Combine(repo, RepoCatalog.MarkerFile);
        var kept = File.ReadAllText(marker);
        File.Delete(marker);
        await watch.RefreshAsync(Ct, strict: true);
        File.WriteAllText(marker, kept);
        github.OpenPrCalls.ShouldBe(2, "an untracked repo asks GitHub nothing");
        await watch.RefreshAsync(Ct);
        github.OpenPrCalls.ShouldBe(3, "tracked again, the kept read is gone, so it is read");
    }

    /// <summary>The repo watch takes its open issues from the one open-issue read and makes no second list, even when that read failed (#1503).</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheSweepsListTheOpenIssuesOnceAndMakeNoSecondListWhenItFails()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        github.Issues[1] = "an issue";

        await Look(repo, github);
        github.IssuesCalls.ShouldBe(0);

        github.OpenIssuesFail = "gh is down";
        await Look(repo, github);
        github.IssuesCalls.ShouldBe(0);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ThisNodesLabelOnAnOpenIssueNoFlightOfItsIsOnIsTakenOffAndNothingElseIs()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        github.Issues[1] = "flying";
        github.Issues[2] = "held";
        github.Issues[3] = "stale";
        github.Issues[4] = "landed";
        github.Issues[5] = "another node's";
        github.SetIssueLabels(1, "pilot node: DE1");
        github.SetIssueLabels(2, "pilot node: DE1");
        github.SetIssueLabels(3, "pilot node: DE1", "bug");
        github.SetIssueLabels(4, "pilot node: DE1");
        github.SetIssueLabels(5, "pilot node: SE1");

        var all = await Look(repo, github, Flight(repo, 1, FlightState.Flying), Flight(repo, 2, FlightState.Held), Flight(repo, 4, FlightState.Landed));

        all.Single().Errors.Where(e => e.Contains("node label")).ShouldBeEmpty();
        github.IssueLabels[1].Keys.ShouldBe(["pilot node: DE1"]);
        github.IssueLabels[2].Keys.ShouldBe(["pilot node: DE1"]);
        github.IssueLabels[3].Keys.ShouldBe(["bug"]);
        github.IssueLabels[4].Keys.ShouldBeEmpty();
        github.IssueLabels[5].Keys.ShouldBe(["pilot node: SE1"]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightOfThisNodeWhoseIssueOrPrLacksTheLabelGetsItAndAnotherNodesLabelIsLeft()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        github.Issues[1] = "flying, made before the label";
        github.Issues[2] = "flying, another node's label on it";
        github.Issues[3] = "landed";
        github.SetIssueLabels(2, "pilot node: SE1");
        github.OpenPrs[repo] =
        [
            GhAnswers.OpenPullRequest(number: 11, title: "TIA1", head: "flight/tia1", labels: ["pilot: changes"]),
            GhAnswers.OpenPullRequest(number: 12, title: "someone's", head: "feat/other"),
        ];

        await Look(repo, github, Flight(repo, 1, FlightState.Flying), Flight(repo, 2, FlightState.Flying), Flight(repo, 3, FlightState.Landed));

        github.IssueLabels[1].Keys.ShouldBe(["pilot node: DE1"]);
        github.IssueLabels[11].Keys.ShouldBe(["pilot node: DE1"]);
        github.IssueLabels[2].Keys.ShouldBe(["pilot node: SE1"]);
        github.IssueLabels.ShouldNotContainKey(3);
        github.IssueLabels.ShouldNotContainKey(12);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASweepGitHubRefusesIsTheRepoStatusErrorNotAStop()
    {
        var repo = Clone();
        var github = new FakeGitHub();
        github.Issues[3] = "stale";
        github.SetIssueLabels(3, "pilot node: DE1");
        github.IssueLabelFails = "no permission";

        var status = (await Look(repo, github)).Single();

        status.Errors.Single(e => e.StartsWith("node label sweep", StringComparison.Ordinal)).ShouldContain("no permission");
    }

    /// <summary>
    /// A repo GitHub says has issues disabled is asked its Ideas and open-issue lists until that answer and not again within IssuesOff.For (#1763),
    /// shows no error line for it, has empty issue and idea rows and an empty open-issue read; a repo beside it is read every refresh.
    /// Slow: the git half runs real git on the clones.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARepoWithIssuesDisabledIsAskedItsIssueListsUntilGitHubSaysSoAndNotAgainForADay()
    {
        var on = Clone();
        var off = Clone("sdlvulkan");
        var key = (string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var github = new FakeGitHub();
        github.IssuesDisabledOf[key(off)] = 0;
        var time = new TimerTime(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));
        var state = new NodeState(new InMemoryJournal(), time);
        var log = new StringWriter();
        // Rows an earlier read left of the repo: the off repo's must be cleared (not merely never written), the other repo's are not its business.
        state.PutIssues("sdlvulkan", [new IssueRow { Repo = "sdlvulkan", Number = 7, Title = "stale issue" }]);
        state.PutIdeas("sdlvulkan", [new IdeaRow { Id = "I8", Repo = "sdlvulkan", Title = "stale idea", State = IdeaState.Noted }]);
        state.PutMilestones("sdlvulkan", [new MilestoneRow { Repo = "sdlvulkan", Number = 1, Title = "stale milestone" }]);
        state.Issues().ShouldContain(i => i.Repo == "sdlvulkan");
        state.Ideas().ShouldContain(i => i.Repo == "sdlvulkan");
        var watch = new RepoWatch(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), new Planes(new GitCli()), github, time)
        {
            IssuesOff = new(time),
            Machine = "DE1",
            Parallelism = 1,
            Error = log,
        };
        int Ideas(string path) => github.MilestoneListsOf.GetValueOrDefault(key(path));
        int Open(string path) => github.OpenIssueListsOf.GetValueOrDefault(key(path));
        int Milestones(string path) => github.OpenMilestoneListsOf.GetValueOrDefault(key(path));

        var statuses = await watch.RefreshAsync(Ct);
        var offStatus = statuses.Single(s => s.Name == "sdlvulkan");
        Ideas(off).ShouldBe(1);
        Open(off).ShouldBe(0, "the first answer ends the other read");
        Milestones(off).ShouldBe(0, "the milestones list is not asked of a repo whose issues are off");
        offStatus.Errors.ShouldNotContain(e => e.Contains("ideas", StringComparison.Ordinal) || e.Contains("open issues", StringComparison.Ordinal) || e.Contains("milestones", StringComparison.Ordinal));
        state.Issues().Where(i => i.Repo == "sdlvulkan").ShouldBeEmpty("the stale issue row is cleared");
        state.Ideas().Where(i => i.Repo == "sdlvulkan").ShouldBeEmpty("the stale idea row is cleared");
        state.Milestones().Where(m => m.Repo == "sdlvulkan").ShouldBeEmpty("the stale milestone row is cleared");
        var offRead = watch.OpenIssuesOf(off).ShouldNotBeNull();
        offRead.Issues.ShouldNotBeNull().Length.ShouldBe(0);
        watch.OpenIssuesOf(off).ShouldNotBeNull().At.ShouldBe(time.GetUtcNow());
        statuses.Single(s => s.Name == "tianwen").Errors.ShouldNotContain(e => !e.StartsWith("git ", StringComparison.Ordinal), "only the fake clone's git errors");

        for (var i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromMinutes(5));
            await watch.RefreshAsync(Ct, strict: true);
        }
        Ideas(off).ShouldBe(1, "not asked again within the day, an explicit refresh included");
        Open(off).ShouldBe(0);
        Ideas(on).ShouldBe(4, "the other repo is read on every explicit refresh (a quiet pass would keep its last read)");
        Open(on).ShouldBe(4);

        time.Advance(watch.IssuesOff.For);
        await watch.RefreshAsync(Ct, strict: true);
        Ideas(off).ShouldBe(2, "asked again once the day is over");
        Ideas(on).ShouldBe(5);

        var lines = log.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Count(l => l.Contains("SharpAstro/sdlvulkan", StringComparison.Ordinal) && l.Contains("has issues disabled", StringComparison.Ordinal) && l.Contains("24 h", StringComparison.Ordinal)).ShouldBe(2, "one line per answer");
    }
}
