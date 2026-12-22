using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2090: one repo whose read throws keeps its last good row with the reason while the others are read, and an ask of the peers that
/// throws is a log line. The throwing read is a real input: a flight row with an empty worktree in a repo that has one worktree.
/// A whole pass that throws keeps the last good rows with the reason on them, and the same failure three times in a row raises one card.
/// Its throwing input is a flight row whose repo path holds a NUL character, which the catalog cannot make a full path of.
/// FakeGitHub, FakeRepoGit, a frozen clock: no real process, no network.
/// </summary>
public sealed class RepoWatchFailureTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2f-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SeededRepos _repos;
    private readonly PrFixClock _clock = new();
    private readonly FakeGitHub _github = new();
    private readonly NodeState _state;
    private readonly StringWriter _log = new();

    public RepoWatchFailureTests()
    {
        _repos = new SeededRepos(_root);
        _clock.Freeze();
        _state = new NodeState(new InMemoryJournal(), _clock);
    }

    public void Dispose() => _repos.Dispose();

    private string Seed(string name) =>
        _repos.Seed(name, remoteUrl: $"https://github.com/SharpAstro/{name}.git", files: new Dictionary<string, string> { [RepoCatalog.MarkerFile] = "# PILOT.md\n" });

    private string SeedWithWorktree(string name)
    {
        var path = Seed(name);
        _repos.Run(path, "worktree", "add", "-q", "-b", "side", Path.Combine(path, ".claude", "worktrees", "side"));
        return path;
    }

    private void BreakReadOf(string path, string code = "BRK1") =>
        _state.PutFlight(new FlightRow
        {
            Code = code, Repo = Path.GetFileName(path), RepoPath = path, Issue = 1, Branch = $"flight/{code}", Worktree = "",
            Base = "origin/main", State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch,
        });

    private void BreakPass() => BreakReadOf(Path.Combine(_root, "n\0ul", "repo"), "NUL1");

    private void HealPass() => _state.UpdateFlight("NUL1", f => f with { RepoPath = Path.Combine(_root, "gone") });

    private async Task FailingPasses(RepoWatch watch, int passes)
    {
        for (var i = 0; i < passes; i++)
        {
            _clock.Advance(watch.Interval);
            await Should.ThrowAsync<ArgumentException>(() => watch.RefreshAsync(Ct));
        }
    }

    private CardRow[] Cards() => [.. _state.Cards(openOnly: false).Where(c => c.Kind == RepoWatch.FailingCardKind)];

    private RepoWatch Watch(Func<IFleet?>? fleet = null, PeerPullRequests? held = null) =>
        new(_state, new RepoCatalog(_state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), _repos.Planes(), _github, _clock)
        {
            IssuesOff = new(_clock), Machine = "DE1", Parallelism = 1, Error = _log, Fleet = fleet, Held = held,
        };

    private sealed class ThrowingFleet : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => throw new InvalidOperationException("the fleet file is torn");
    }

    [Fact]
    public async Task ARepoWhoseReadThrowsKeepsItsLastGoodRowWithOneLineAndTheOthersAreRead()
    {
        var broken = SeedWithWorktree("broken");
        Seed("fine");
        var watch = Watch();
        var good = (await watch.RefreshAsync(Ct)).Single(s => s.Name == "broken");
        good.Errors.ShouldBeEmpty();
        BreakReadOf(broken);

        _clock.Advance(watch.Interval);
        var first = await watch.RefreshAsync(Ct);
        _clock.Advance(watch.Interval);
        var second = await watch.RefreshAsync(Ct);

        foreach (var pass in new[] { first, second })
        {
            var row = pass.Single(s => s.Name == "broken");
            row.Unread.ShouldBeFalse();
            row.UpdatedAt.ShouldBe(good.UpdatedAt);
            row.GitHubReadAt.ShouldBe(good.GitHubReadAt);
            var line = row.Errors.ShouldHaveSingleItem();
            line.ShouldStartWith("not read: ");
            line.ShouldContain("path");
            line.ShouldEndWith($"; this is the read of {good.UpdatedAt.ToUniversalTime():u}");
        }
        second.Single(s => s.Name == "fine").UpdatedAt.ShouldBe(_clock.GetUtcNow());
        second.Single(s => s.Name == "fine").Errors.ShouldBeEmpty();
        _state.Repos().ShouldNotBeNull().Repos.ShouldBe(second);
        _log.ToString().ShouldContain("was not read");

        _state.UpdateFlight("BRK1", f => f with { Worktree = Path.Combine(broken, "gone") });
        _clock.Advance(watch.Interval);
        var after = (await watch.RefreshAsync(Ct)).Single(s => s.Name == "broken");

        after.Errors.ShouldBeEmpty();
        after.UpdatedAt.ShouldBe(_clock.GetUtcNow());
    }

    [Fact]
    public async Task ARepoThatThrowsOnItsFirstReadGivesAnUnreadRowWithTheLine()
    {
        var broken = SeedWithWorktree("broken");
        Seed("fine");
        BreakReadOf(broken);

        var statuses = await Watch().RefreshAsync(Ct);

        var row = statuses.Single(s => s.Name == "broken");
        row.Unread.ShouldBeTrue();
        row.GitHub.ShouldBe("SharpAstro/broken");
        row.Errors.ShouldHaveSingleItem().ShouldStartWith("not read: ");
        statuses.Single(s => s.Name == "fine").Unread.ShouldBeFalse();
    }

    [Fact]
    public async Task AnAskOfThePeersThatThrowsIsALogLineAndTheReposAreReadHere()
    {
        var path = Seed("fine");
        var held = new PeerPullRequests(() => null, _clock);

        var statuses = await Watch(fleet: () => new ThrowingFleet(), held: held).RefreshAsync(Ct);

        statuses.ShouldHaveSingleItem().Errors.ShouldBeEmpty();
        _github.OpenIssueListsOf.GetValueOrDefault(path).ShouldBe(1);
        _log.ToString().ShouldContain("the fleet file is torn");
    }

    [Fact]
    public async Task AFailedPassAnswersTheLastGoodRowsAndKeepsWhyOnTheRow()
    {
        Seed("fine");
        var watch = Watch();
        var good = await watch.RefreshAsync(Ct);
        var readAt = _state.Repos().ShouldNotBeNull().ReadAt;
        BreakPass();
        _clock.Advance(watch.Interval);
        var since = _clock.GetUtcNow();

        (await watch.StatusAsync(refresh: true, Ct)).ShouldBe(good);
        _clock.Advance(watch.Interval);
        (await watch.StatusAsync(refresh: true, Ct)).ShouldBe(good);
        (await watch.StatusAsync(refresh: false, Ct)).ShouldBe(good);

        var row = _state.Repos().ShouldNotBeNull();
        row.ReadAt.ShouldBe(readAt);
        row.Repos.ShouldBe(good);
        var failing = row.Failing.ShouldNotBeNull();
        failing.Why.ShouldContain("Null character");
        failing.Since.ShouldBe(since);

        // A watch started on the restored row has no read of its own, and answers the row's repos; since when stays.
        _clock.Advance(watch.Interval);
        (await Watch().StatusAsync(refresh: false, Ct)).ShouldBe(good);
        _state.Repos().ShouldNotBeNull().Failing.ShouldNotBeNull().Since.ShouldBe(since);
        _state.Repos().ShouldNotBeNull().ReadAt.ShouldBe(readAt);
    }

    [Fact]
    public async Task AFailedPassWithNoRepoKnownStillCarriesTheReason()
    {
        BreakPass();

        (await Watch().StatusAsync(refresh: false, Ct)).ShouldBeEmpty();

        var row = _state.Repos().ShouldNotBeNull();
        row.ReadAt.ShouldBeNull();
        row.Failing.ShouldNotBeNull().Why.ShouldContain("Null character");
    }

    [Fact]
    public async Task AGoodPassClearsTheReasonAtOnce()
    {
        Seed("fine");
        var watch = Watch();
        await watch.RefreshAsync(Ct);
        BreakPass();
        await Should.ThrowAsync<ArgumentException>(() => watch.RefreshAsync(Ct));
        _state.Repos().ShouldNotBeNull().Failing.ShouldNotBeNull();
        HealPass();

        // The clock has not moved and nothing else changed.
        await watch.RefreshAsync(Ct);

        _state.Repos().ShouldNotBeNull().Failing.ShouldBeNull();
    }

    [Fact]
    public async Task TheThirdSameFailureRaisesOneCardThatAGoodReadCloses()
    {
        Seed("fine");
        BreakPass();
        var watch = Watch();

        await FailingPasses(watch, 2);
        Cards().ShouldBeEmpty();
        await FailingPasses(watch, 1);
        var card = Cards().ShouldHaveSingleItem();
        card.Kind.ShouldBe("repo-watch");
        card.State.ShouldBe(CardState.Open);
        card.Title.ShouldContain("no repo is being read");
        card.Detail.ShouldNotBeNull().ShouldContain("Null character");

        await FailingPasses(watch, 10);
        Cards().ShouldHaveSingleItem().State.ShouldBe(CardState.Open);

        HealPass();
        await watch.RefreshAsync(Ct);

        Cards().ShouldHaveSingleItem().State.ShouldNotBe(CardState.Open);
    }

    [Fact]
    public async Task ACardRaisedBeforeARestartClosesOnTheFirstGoodRead()
    {
        Seed("fine");
        BreakPass();
        await FailingPasses(Watch(), 3);
        Cards().ShouldHaveSingleItem().State.ShouldBe(CardState.Open);
        HealPass();

        await Watch().RefreshAsync(Ct);

        Cards().ShouldHaveSingleItem().State.ShouldNotBe(CardState.Open);
    }

    [Fact]
    public async Task AFailureThatDiffersStartsItsCountAgain()
    {
        var broken = SeedWithWorktree("broken");
        BreakReadOf(broken);
        var watch = Watch();
        await watch.RefreshAsync(Ct);
        await watch.RefreshAsync(Ct);
        _state.UpdateFlight("BRK1", f => f with { Worktree = "n\0ul" });

        await watch.RefreshAsync(Ct);
        await watch.RefreshAsync(Ct);
        Cards().ShouldBeEmpty();
        await watch.RefreshAsync(Ct);

        Cards().ShouldHaveSingleItem().Title.ShouldContain("broken is not read");
    }

    [Fact]
    public async Task SeveralReposFailingAreOneCardNamingThem()
    {
        BreakReadOf(SeedWithWorktree("broken"));
        BreakReadOf(SeedWithWorktree("other"), "BRK2");
        var watch = Watch();

        for (var i = 0; i < 4; i++)
        {
            await watch.RefreshAsync(Ct);
        }

        Cards().ShouldHaveSingleItem().Title.ShouldContain("2 repos are not read (broken, other)");
    }

    [Fact]
    public async Task AnAskOfThePeersThatKeepsThrowingRaisesTheCard()
    {
        Seed("fine");
        var watch = Watch(fleet: () => new ThrowingFleet(), held: new PeerPullRequests(() => null, _clock));

        await watch.RefreshAsync(Ct);
        await watch.RefreshAsync(Ct);
        Cards().ShouldBeEmpty();
        await watch.RefreshAsync(Ct);

        Cards().ShouldHaveSingleItem().Title.ShouldContain("the peers are not asked");
    }

    [Fact]
    public async Task APassCutOffByTheNodeStoppingCountsForNothing()
    {
        Seed("fine");
        var watch = Watch();
        await watch.StartAsync(Ct);
        await watch.FirstPass.WaitAsync(Ct);
        await watch.StopAsync(CancellationToken.None);
        BreakPass();

        await FailingPasses(watch, RepoWatch.FailuresBeforeCard + 1);

        Cards().ShouldBeEmpty();
        _state.Repos().ShouldNotBeNull().Failing.ShouldBeNull();
    }

    [Fact]
    public async Task TheFirstFailureLogsTheWholeExceptionAndARepeatOnlyItsMessage()
    {
        BreakPass();

        await FailingPasses(Watch(), 2);

        var log = _log.ToString();
        log.Split("System.ArgumentException").Length.ShouldBe(2);
        log.Split("a whole read failed").Length.ShouldBe(3);
    }

    [Fact]
    public async Task ReadEveryRepoCompletesAfterQuietPassesFailingPasses()
    {
        BreakPass();
        var watch = Watch();

        await FailingPasses(watch, watch.QuietPasses - 1);
        watch.ReadEveryRepo.IsCompleted.ShouldBeFalse();
        await FailingPasses(watch, 1);

        watch.ReadEveryRepo.IsCompletedSuccessfully.ShouldBeTrue();
    }
}
