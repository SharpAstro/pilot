using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2090: one repo whose read throws keeps its last good row with the reason while the others are read, and an ask of the peers that
/// throws is a log line. The throwing read is a real input: a flight row with an empty worktree in a repo that has one worktree.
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

    private void BreakReadOf(string path) =>
        _state.PutFlight(new FlightRow
        {
            Code = "BRK1", Repo = Path.GetFileName(path), RepoPath = path, Issue = 1, Branch = "flight/brk1", Worktree = "",
            Base = "origin/main", State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch,
        });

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
}
