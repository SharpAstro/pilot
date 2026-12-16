using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The live read of the pull request watch (#1809): the repos of live interactive sessions are searched alone every 60 s, whatever the
/// idle interval, merged into the held row, and pr-heads.json is written after each. The clock is the pace tests' <see cref="PaceTime"/>,
/// GitHub is the fake, and a session's repo is a temp folder with a git origin.
/// </summary>
public sealed class PullRequestWatchLiveTests : IDisposable
{
    private const string Pilot = "SharpAstro/pilot";
    private const string Outside = "sebgod/claude-statusline";
    private const string FullCaller = "PullRequestWatch > GhCli.OpenPullRequestsInAsync";
    private const string LiveCaller = "PullRequestWatch.LiveSessions > GhCli.OpenPullRequestsInAsync";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Noon = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2l-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    // A clone outside the catalog's repo roots, as a sebgod/ clone is.
    private readonly string _elsewhere = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2e-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        TestDirs.DeleteTree(_root);
        TestDirs.DeleteTree(_elsewhere);
    }

    private sealed record Rig(PullRequestWatch Watch, PaceTime Time, FakeGitHub GitHub, StringWriter Log, PageViews Views, NodeState State, string HeadsFile)
    {
        public string[] Callers => [.. GitHub.SearchCallers];

        public int Full => Callers.Count(c => c == FullCaller);

        public int Live => Callers.Count(c => c == LiveCaller);

        public string Lines => Log.ToString().ReplaceLineEndings("\n");

        public async Task SettledAsync(int reads) => await Until(() => GitHub.Searches.Count == reads && Time.Waiting == 1);

        public async Task PassAsync(int minutes)
        {
            for (var i = 0; i < minutes; i++)
            {
                Time.Advance(TimeSpan.FromMinutes(1));
                await Until(() => Time.Waiting == 1);
            }
        }

        public DateTimeOffset? HeadsReadAt(string repo)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(HeadsFile));
            return doc.RootElement.GetProperty("repos").TryGetProperty(repo, out var r) ? r.GetProperty("readAt").GetDateTimeOffset() : null;
        }

        public bool HeadsHas(string repo, string head)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(HeadsFile));
            return doc.RootElement.GetProperty("repos").TryGetProperty(repo, out var r) && r.GetProperty("heads").TryGetProperty(head, out _);
        }

        public string? HeadState(string repo, string head)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(HeadsFile));
            return doc.RootElement.GetProperty("repos").GetProperty(repo).GetProperty("heads").GetProperty(head).GetProperty("state").GetString();
        }
    }

    private static PullRequestRow Fixture() =>
        PullRequestSearch.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PullRequests", "ready.json"))).PullRequests.Single();

    private static void MakeRepo(string folder, string origin)
    {
        var git = Path.Combine(folder, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(git, "config"), $"[remote \"origin\"]\n\turl = {origin}\n");
    }

    private Rig NewRig(bool outsideToo = false, TimeSpan? idle = null)
    {
        var pilot = Path.Combine(_root, "pilot");
        MakeRepo(pilot, "https://github.com/SharpAstro/pilot.git");
        // A clone is read on GitHub only when pilot works in it: its PILOT.md says so.
        File.WriteAllText(Path.Combine(pilot, RepoCatalog.MarkerFile), "rules");
        if (outsideToo)
        {
            MakeRepo(Path.Combine(_elsewhere, "claude-statusline"), "git@github.com:sebgod/claude-statusline.git");
        }
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        github.PutPullRequest(Fixture() with { Repo = Pilot });
        if (outsideToo)
        {
            github.PutPullRequest(Fixture() with { Repo = Outside, Number = 7, Head = "feature/status" });
        }
        var time = new PaceTime(Noon);
        var views = new PageViews();
        var log = new StringWriter();
        var heads = Path.Combine(_root, "data", "pr-heads.json");
        var watch = new PullRequestWatch(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), github, time)
        {
            Budget = new GhBudget(time),
            Views = views,
            Idle = () => idle ?? NodeSettings.DefaultPrWatchIdle,
            Heads = new PrHeadsFile(heads) { Machine = "DE1" },
            Machine = "DE1",
        };
        watch.Error = TextWriter.Synchronized(log);
        return new Rig(watch, time, github, log, views, state, heads);
    }

    private static SessionRow Session(string id, string cwd) => new()
    {
        Id = id, SessionId = id, Name = id, Kind = SessionKind.Interactive, Cwd = cwd, Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 1,
        State = SessionState.Working, SpendWeighted = 0, StartedAt = Noon, LastResponseAt = Noon,
    };

    private string PilotDir => Path.Combine(_root, "pilot");

    private string OutsideDir => Path.Combine(_elsewhere, "claude-statusline");

    private static async Task Until(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(until, "the watch did not get there");
            await Task.Delay(10, Ct);
        }
    }

    private static ClosedPullRequest ClosedPr(int number, DateTimeOffset at, string state = "merged", string repo = Pilot) =>
        new(repo, number, $"https://github.com/{repo}/pull/{number}", $"closed-{number}", state, at);

    [Fact]
    public async Task AFullReadAsksForPrsClosedSinceSevenDaysBeforeItsClockInTheCallOfTheOpenOnesAndKeepsThemBesideThem()
    {
        var rig = NewRig();
        rig.GitHub.PutClosed([ClosedPr(500, Noon.AddDays(-1)), ClosedPr(501, Noon.AddDays(-3), "closed"), ClosedPr(502, Noon.AddDays(-7).AddHours(-2)), ClosedPr(503, Noon.AddDays(-30))]);
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);

            // One call, the bound from the watch's clock.
            rig.GitHub.Searches.Count.ShouldBe(1);
            rig.GitHub.ClosedSinces.ShouldBe([Noon.AddDays(-7)]);
            var row = rig.State.PullRequests().ShouldNotBeNull();
            // The merged and the closed PR are kept with their states; the one closed over 7 days ago (listed by the date's day) is dropped.
            row.Closed.Select(c => (c.Number, c.State)).ShouldBe([(500, "merged"), (501, "closed")]);
            row.PullRequests.Length.ShouldBe(1);
            // The page's counts and groups never count them.
            row.Summary().ShouldStartWith("1 open");
            row.Groups().Single().PullRequests.Length.ShouldBe(1);
            rig.Lines.ShouldContain(", 2 merged or closed in 7 days (+0 points)");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AClosedAnswerThatNeedsMorePagesIsNamedWithThePointsItAddedAndAPrListedOpenAndClosedStaysOpenOnly()
    {
        var rig = NewRig();
        var open = Fixture();
        rig.GitHub.PutClosed([ClosedPr(500, Noon.AddDays(-1)), ClosedPr(501, Noon.AddDays(-2)), ClosedPr(open.Number, Noon.AddDays(-1)) with { Url = open.Url }]);
        rig.GitHub.ClosedPageSize = 1;
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);

            var row = rig.State.PullRequests().ShouldNotBeNull();
            row.Closed.Select(c => c.Number).ShouldBe([500, 501]);
            // Three closed entries over pages of one: two later calls asked only the closed search, 3 points each.
            rig.Lines.ShouldContain(", 2 merged or closed in 7 days (+6 points)");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALiveReadGetsItsReposClosedPrsInItsOneSearchAndNamesThemInItsLine()
    {
        var rig = NewRig(outsideToo: true);
        rig.GitHub.PutClosed([ClosedPr(500, Noon.AddDays(-1)), ClosedPr(8, Noon.AddDays(-2), "closed", Outside)]);
        rig.State.PutSession(Session("a", PilotDir));
        rig.State.PutSession(Session("b", OutsideDir));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            var fullCost = rig.State.PullRequests().ShouldNotBeNull().Cost;
            await rig.PassAsync(1);

            // The full read took both repos; the live read searched only the session's repo, once, for the same points.
            rig.Live.ShouldBe(1);
            rig.GitHub.ClosedSinces.Count.ShouldBe(2);
            rig.GitHub.ClosedSinces.Last().ShouldBe(rig.Time.GetUtcNow().AddDays(-7));
            rig.State.PullRequests().ShouldNotBeNull().Closed.Select(c => c.Number).Order().ShouldBe([8, 500]);
            rig.Lines.ShouldContain("(live: ");
            rig.Lines.Split('\n').Last(l => l.Contains("(live: ")).ShouldContain(", 2 merged or closed in 7 days (+0 points)");
            // The same points as the full read's one search: the closed PRs fit its page.
            fullCost.ShouldBe(rig.GitHub.SearchCost);
            rig.Lines.Split('\n').Last(l => l.Contains("(live: ")).ShouldContain($"{rig.GitHub.SearchCost} GraphQL points");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AHeldEntryThatAgesPastSevenDaysIsDroppedAtTheNextReadEvenWhenItsRepoIsNotReadAgain()
    {
        var rig = NewRig();
        rig.GitHub.PutClosed([ClosedPr(500, Noon.AddDays(-6).AddHours(-1))]);
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            rig.State.PullRequests().ShouldNotBeNull().Closed.Select(c => c.Number).ShouldBe([500]);

            // A day on the repo's search fails, so nothing of it is read again: the entry is still listed on GitHub, and only the held
            // entry's own age (now past the 7 days) can drop it.
            rig.GitHub.SearchFail.Add(Pilot);
            rig.Time.Advance(TimeSpan.FromDays(1));
            await Until(() => rig.GitHub.Searches.Count == 2 && rig.State.PullRequests().ShouldNotBeNull().Errors.Length > 0);

            rig.GitHub.ClosedOnGitHub.Keys.ShouldContain((Pilot, 500));
            var row = rig.State.PullRequests().ShouldNotBeNull();
            row.RepoReads.Single(s => s.Repo == Pilot).ReadAt.ShouldBe(Noon);
            row.Closed.ShouldBeEmpty();
            // The open PR held from the first read stands, as a repo not read keeps what it had.
            row.PullRequests.Select(p => p.Number).ShouldBe([Fixture().Number]);
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnActiveSessionsRepoIsSearchedAloneEveryMinuteAndItsHeadsEntryIsNeverOlderThan90SecondsWhileTheFullReadKeepsItsIdleInterval()
    {
        var rig = NewRig();
        rig.State.PutSession(Session("a", PilotDir));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            for (var minute = 1; minute <= 29; minute++)
            {
                await rig.PassAsync(1);
                var readAt = rig.HeadsReadAt(Pilot).ShouldNotBeNull();
                (rig.Time.GetUtcNow() - readAt).ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(90), $"at minute {minute}");
            }

            // The start read and the one at 15 minutes are full; every other minute a live read of the one repo.
            rig.Full.ShouldBe(2);
            rig.Live.ShouldBe(28);
            rig.GitHub.Searches.Select(s => string.Join(",", s)).Distinct().ShouldBe([Pilot]);
            rig.HeadsHas(Pilot, Fixture().Head.ShouldNotBeNull()).ShouldBeTrue();
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AMergedPrTheNodeForgotIsWrittenAsMergedNeverAsOpenWhenALiveReadStillSearchesItAsOpen()
    {
        var rig = NewRig();
        rig.State.PutSession(Session("a", PilotDir));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            rig.HeadsHas(Pilot, Fixture().Head.ShouldNotBeNull()).ShouldBeTrue();

            // The node lands the PR; a lagging search still lists it.
            rig.State.ForgetPullRequest(Pilot, Fixture().Number);
            await rig.PassAsync(1);

            rig.Live.ShouldBe(1);
            rig.HeadsHas(Pilot, Fixture().Head.ShouldNotBeNull()).ShouldBeTrue();
            rig.HeadState(Pilot, Fixture().Head.ShouldNotBeNull()).ShouldBe("merged");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ThreeSessionsInTwoReposCostOneSearchALiveRead()
    {
        var rig = NewRig(outsideToo: true);
        rig.State.PutSession(Session("a", PilotDir));
        rig.State.PutSession(Session("b", Path.Combine(PilotDir, ".git")));
        rig.State.PutSession(Session("c", OutsideDir));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            await rig.PassAsync(1);

            rig.GitHub.Searches.Count.ShouldBe(2);
            rig.Callers.ShouldBe([FullCaller, LiveCaller]);
            rig.GitHub.Searches.Last().ShouldBe([Pilot, Outside], ignoreOrder: true);
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WithNoLiveSessionTheReadsAreExactlyTheIdleOnes()
    {
        var rig = NewRig();
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            await rig.PassAsync(59);

            rig.GitHub.Searches.Count.ShouldBe(4);
            rig.Live.ShouldBe(0);
            rig.Lines.ShouldNotContain("live sessions");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ASessionsRepoOutsideTheCatalogIsReadAndKeptWhileActiveAndLeavesAtTheFirstFullReadAfterItWentQuiet()
    {
        var rig = NewRig(outsideToo: true);
        var session = Session("c", OutsideDir);
        rig.State.PutSession(session);
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            rig.State.PullRequests().ShouldNotBeNull().PullRequests.Select(p => p.Repo).ShouldContain(Outside);
            rig.HeadsHas(Outside, "feature/status").ShouldBeTrue();

            await rig.PassAsync(3);
            rig.Live.ShouldBe(3);
            rig.State.PullRequests().ShouldNotBeNull().PullRequests.Select(p => p.Repo).ShouldContain(Outside);

            // The session ends: live reads stop, and the 15 minute read lets the repo go.
            rig.State.PutSession(session with { State = SessionState.Ended });
            await rig.PassAsync(12);
            rig.Live.ShouldBe(3);
            rig.State.PullRequests().ShouldNotBeNull().PullRequests.Select(p => p.Repo).ShouldNotContain(Outside);
            rig.State.PullRequests().ShouldNotBeNull().PullRequests.Select(p => p.Repo).ShouldContain(Pilot);
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALiveReadLeavesOtherReposPrsStampsErrorsAndTheRowsReadAtAsHeld()
    {
        var rig = NewRig(outsideToo: true);
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            // Quiet start: no session, so the first read reached the outside repo only if it is tracked; here it is not.
            rig.State.PullRequests().ShouldNotBeNull().PullRequests.Select(p => p.Repo).ShouldBe([Pilot]);
            var held = rig.State.PullRequests().ShouldNotBeNull() with { Errors = [new PullRequestsError { Org = "SomeOrg", Message = "offline" }] };
            rig.State.PutPullRequests(held);
            var pilotStamp = held.RepoReads.Single(s => s.Repo == Pilot);

            // A new PR in pilot, and a session in the outside repo: only the outside repo is searched, so the new one is not seen yet.
            rig.GitHub.PutPullRequest(Fixture() with { Repo = Pilot, Number = 99, Head = "other" });
            rig.State.PutSession(Session("c", OutsideDir));
            rig.Time.Advance(TimeSpan.FromMinutes(1));
            await rig.SettledAsync(2);

            rig.GitHub.Searches.Last().ShouldBe([Outside]);
            var row = rig.State.PullRequests().ShouldNotBeNull();
            row.PullRequests.Where(p => p.Repo == Pilot).Select(p => p.Number).ShouldBe([Fixture().Number]);
            row.PullRequests.Select(p => p.Repo).ShouldContain(Outside);
            row.RepoReads.Single(s => s.Repo == Pilot).ShouldBe(pilotStamp);
            row.RepoReads.Single(s => s.Repo == Outside).ReadAt.ShouldBe(rig.Time.GetUtcNow());
            row.Errors.ShouldBe(held.Errors);
            row.ReadAt.ShouldBe(held.ReadAt);
            row.Orgs.ShouldContain("sebgod");
            rig.HeadsHas(Pilot, "other").ShouldBeFalse();
            rig.HeadsHas(Outside, "feature/status").ShouldBeTrue();
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALiveReadUnderARateLimitAsksGitHubNothing()
    {
        // The limit is met by the start read: no live read asks anything until the reset.
        var limited = NewRig();
        limited.GitHub.RateLimited = (true, Noon.AddMinutes(10));
        limited.State.PutSession(Session("a", PilotDir));
        await limited.Watch.StartAsync(Ct);
        try
        {
            await limited.SettledAsync(1);
            await limited.PassAsync(9);
            limited.GitHub.Searches.Count.ShouldBe(1);
        }
        finally
        {
            await limited.Watch.StopAsync(CancellationToken.None);
        }

        // The limit is met by a live read: it asks once, and nothing more until the reset.
        var rig = NewRig();
        rig.State.PutSession(Session("a", PilotDir));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            rig.GitHub.RateLimited = (true, Noon.AddMinutes(10));
            await rig.PassAsync(1);
            rig.GitHub.Searches.Count.ShouldBe(2);
            rig.Callers[1].ShouldBe(LiveCaller);
            await rig.PassAsync(8);
            rig.GitHub.Searches.Count.ShouldBe(2);
            rig.State.PullRequests().ShouldNotBeNull().PullRequests.ShouldNotBeEmpty("the held row stays");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALiveReadsLineEndsWithItsSessionsAndPointsAndItsSearchRunsUnderTheLiveCounterScope()
    {
        var rig = NewRig();
        rig.State.PutSession(Session("a", PilotDir));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            await rig.PassAsync(1);

            var lines = rig.Lines.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            lines.Length.ShouldBe(2);
            lines[0].ShouldEndWith("3 GraphQL points, 4900 left (node started)");
            lines[1].ShouldEndWith("1 read here in 1 search, 3 GraphQL points, 4900 left (live: SharpAstro/pilot; flying: )");
            rig.Callers.ShouldBe([FullCaller, LiveCaller]);
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WhilePullRequestsIsShownTheMinuteFullReadsLeaveNoLiveReadDue()
    {
        var rig = NewRig();
        rig.State.PutSession(Session("a", PilotDir));
        rig.Views.Say(new object(), ClientPages.PullRequests);
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            await rig.PassAsync(10);

            rig.Full.ShouldBe(11);
            rig.Live.ShouldBe(0);
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ARefreshAskedWhileALiveReadRunsWaitsItOutAndReadsFullyAfterIt()
    {
        var rig = NewRig();
        rig.State.PutSession(Session("a", PilotDir));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            var held = rig.GitHub.HoldSearches();
            rig.Time.Advance(TimeSpan.FromMinutes(1));
            await Until(() => rig.GitHub.Searches.Count == 2);

            var refresh = rig.Watch.RefreshAsync(Ct);
            await Task.Delay(50, Ct);
            rig.GitHub.Searches.Count.ShouldBe(2, "a full read never runs beside a live one");
            held.SetResult();
            (await refresh).ShouldNotBeNull();

            rig.GitHub.Searches.Count.ShouldBe(3);
            rig.Callers[1].ShouldBe(LiveCaller);
            rig.Lines.ShouldContain("(refresh asked)");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }
}
