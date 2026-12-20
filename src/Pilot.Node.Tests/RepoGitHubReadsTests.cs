using System.Net;
using Node.Lib.Hosting;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1503, its answering half: a node can tell a granted peer its repo watch's last whole GitHub read of the repos the peer names. In memory:
/// FakeRepoGit and FakeGitHub, a frozen clock; no real process and no wall-clock wait.
/// </summary>
public sealed class RepoGitHubReadsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2g-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SeededRepos _repos;
    private readonly PrFixClock _clock = new();
    private readonly FakeGitHub _github = new();
    private readonly NodeState _state;
    private readonly PriorityReadCache _priorities;

    public RepoGitHubReadsTests()
    {
        _repos = new SeededRepos(_root);
        _clock.Freeze();
        _state = new NodeState(new InMemoryJournal(), _clock);
        _priorities = new PriorityReadCache(GhCli.PriorityFresh, _clock);
    }

    // The levels as the node's GhCli keeps them: a whole read of the repo's priorities that began `age` ago.
    private async Task KeepPrioritiesAsync(string path, TimeSpan age) =>
        await _priorities.GetAsync(path, _clock.GetUtcNow() - age, () => Task.FromResult((new Dictionary<int, IssuePriority>(), true)));

    public void Dispose() => _repos.Dispose();

    private string Seed(string name)
    {
        _repos.Seed(name, remoteUrl: $"https://github.com/SharpAstro/{name}.git", files: new Dictionary<string, string> { [RepoCatalog.MarkerFile] = "# PILOT.md\n" });
        return Path.Combine(_root, name);
    }

    private RepoWatch Watch() =>
        new(_state, new RepoCatalog(_state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), _repos.Planes(), _github, _clock)
        {
            IssuesOff = new(_clock),
            Machine = "DE1",
            Parallelism = 1,
            Priorities = _priorities,
        };

    [Fact]
    public async Task AReadRepoIsAnsweredWithItsWholeReadStampedWithTheTimeAndTheNode()
    {
        var path = Seed("alpha");
        var milestone = _github.AddMilestone(path, "v1", description: "first", openIssues: 1);
        _github.AddMilestone(path, "Ideas");
        var issue = _github.AddIssue(path, "Open one", "v1", body: "the body", author: "ada");
        _github.AddIssue(path, "An idea", "Ideas");
        _github.AddIssue(path, "A closed idea", "Ideas", open: false);
        await KeepPrioritiesAsync(path, TimeSpan.Zero);
        var watch = Watch();

        await watch.RefreshAsync(Ct);

        var read = watch.RawReadsOf(["SharpAstro/alpha"]).ShouldHaveSingleItem();
        read.Repo.ShouldBe("SharpAstro/alpha");
        read.Machine.ShouldBe("DE1");
        read.ReadAt.ShouldBe(_clock.GetUtcNow());
        read.PrioritiesReadAt.ShouldBe(_clock.GetUtcNow());
        read.IssuesOff.ShouldBeFalse();
        var open = read.Issues.Single(i => i.Number == issue.Number);
        open.Title.ShouldBe("Open one");
        open.Body.ShouldBe("the body");
        open.Author.ShouldBe("ada");
        open.Milestone.ShouldBe("v1");
        open.Url.ShouldBe(issue.Url);
        open.CreatedAt.ShouldBe(issue.CreatedAt);
        open.UpdatedAt.ShouldBe(issue.UpdatedAt);
        read.Milestones.ShouldContain(m => m.Number == milestone.Number && m.Title == "v1" && m.Description == "first");
        read.Ideas.Count(i => i.Open).ShouldBe(1);
        read.Ideas.Count(i => !i.Open).ShouldBe(1, "the Ideas milestone's closed issues are part of the read");
    }

    [Fact]
    public async Task AReadWhoseLevelsWereServedFromAKeptPriorityReadCarriesThatReadsAge()
    {
        var path = Seed("zeta");
        _github.AddMilestone(path, "v1");
        _github.AddIssue(path, "Open one", "v1");
        var age = TimeSpan.FromMinutes(5);
        await KeepPrioritiesAsync(path, age);
        var watch = Watch();

        await watch.RefreshAsync(Ct);

        var read = watch.RawReadsOf(["SharpAstro/zeta"]).ShouldHaveSingleItem();
        read.ReadAt.ShouldBe(_clock.GetUtcNow());
        read.PrioritiesReadAt.ShouldBe(_clock.GetUtcNow() - age, "the levels are as old as the kept read that served them, not the issue read");
    }

    [Fact]
    public async Task AReadWithOpenIssuesAndNoKeptLevelsSaysNoPriorityTime()
    {
        var path = Seed("eta");
        _github.AddMilestone(path, "v1");
        _github.AddIssue(path, "Open one", "v1");
        var watch = Watch();

        await watch.RefreshAsync(Ct);

        var read = watch.RawReadsOf(["SharpAstro/eta"]).ShouldHaveSingleItem();
        read.PrioritiesReadAt.ShouldBeNull("no whole priority read is kept, so no peer may take the read as having priorities");
    }

    [Fact]
    public async Task AReadWithNoOpenIssueHasItsPrioritiesAsOfTheRead()
    {
        Seed("theta");
        var watch = Watch();

        await watch.RefreshAsync(Ct);

        var read = watch.RawReadsOf(["SharpAstro/theta"]).ShouldHaveSingleItem();
        read.PrioritiesReadAt.ShouldBe(_clock.GetUtcNow(), "with no open issue there are no levels to be old");
    }

    [Fact]
    public async Task ARepoWithIssuesOffIsAnsweredAsOffWithEmptyLists()
    {
        var path = Seed("beta");
        _github.IssuesDisabledOf[Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))] = 0;
        var watch = Watch();

        await watch.RefreshAsync(Ct);

        var read = watch.RawReadsOf(["SharpAstro/beta"]).ShouldHaveSingleItem();
        read.IssuesOff.ShouldBeTrue();
        read.Issues.ShouldBeEmpty();
        read.Ideas.ShouldBeEmpty();
        read.PrioritiesReadAt.ShouldBeNull();
    }

    [Fact]
    public async Task NoneIsAnsweredForAnUnreadAFailedOrAnUntrackedRepo()
    {
        Seed("gamma");
        Seed("delta");
        _github.OpenIssuesFail = "gh could not reach GitHub";
        var watch = Watch();

        watch.RawReadsOf(["SharpAstro/gamma"]).ShouldBeEmpty("nothing read yet");

        await watch.RefreshAsync(Ct);

        watch.RawReadsOf(["SharpAstro/gamma", "SharpAstro/delta"]).ShouldBeEmpty("a read that was not whole is not kept");
        watch.RawReadsOf(["SharpAstro/nowhere"]).ShouldBeEmpty("a repo this node does not track");
        watch.RawReadsOf([""]).ShouldBeEmpty();

        _github.OpenIssuesFail = null;
        await watch.RefreshAsync(Ct, strict: true);
        watch.RawReadsOf(["SharpAstro/gamma", "sharpastro/DELTA", "SharpAstro/nowhere"]).Length.ShouldBe(2, "a later whole read is kept; the name's case does not matter");
    }

    [Fact]
    public async Task ARepoWhoseNextReadFailsLosesItsKeptRead()
    {
        Seed("eps");
        var watch = Watch();
        await watch.RefreshAsync(Ct);
        watch.RawReadsOf(["SharpAstro/eps"]).ShouldHaveSingleItem();

        _github.OpenIssuesFail = "gh could not reach GitHub";
        await watch.RefreshAsync(Ct, strict: true);

        watch.RawReadsOf(["SharpAstro/eps"]).ShouldBeEmpty();
    }

    [Fact]
    public void TheRouteIsReadOnlyAndNeedsAGrantTokenOrAPersonNot()
    {
        var lan = IPAddress.Parse("192.168.1.20");
        NodeApp.Classify(NodeWire.RepoGitHubReadsRoute, "GET", 47731, lan, 0).ShouldBe(NodeRouteAccess.Command, "a grant's token is checked for it, as for the repo status");
        NodeApp.Classify(NodeWire.RepoGitHubReadsRoute, "POST", 47731, lan, 0).ShouldBe(NodeRouteAccess.ThisMachineOnly, "it changes nothing, so no write is open on it");
        NodeApp.Classify(NodeWire.RepoGitHubReadsRoute, "DELETE", 47731, lan, 0).ShouldBe(NodeRouteAccess.ThisMachineOnly);
    }

    [Fact]
    public async Task AnOlderPeerThatCannotSayAnswersNone()
    {
        NodeWire.Version.ShouldBeGreaterThanOrEqualTo(43);
        IFleetPeer peer = new SilentPeer();
        (await peer.RepoGitHubReadsAsync(["SharpAstro/alpha"], Ct)).ShouldBeNull();
    }

    private sealed class SilentPeer : IFleetPeer
    {
        public string Name => "OLD";

        public string Endpoint => "old.local:47731";

        public bool HasGrant => true;

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
