using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1503, its taking half: one node reads a repo's GitHub issue half and the others use its read. The repo watch asks the chosen reader peer, once per pass
/// for all the repos left to it, and uses a usable answer exactly as its own read; it reads itself when it is the reader or the answer cannot be used.
/// FakeGitHub, FakeRepoGit, a fake fleet whose peer answers the reads, a frozen clock: no real process, no network. This node is DE1; the peer is AA1 (the lower
/// name, so the reader) unless a test says otherwise.
/// </summary>
public sealed class RepoWatchShareTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SeededRepos _repos;
    private readonly PrFixClock _clock = new();
    private readonly FakeGitHub _github = new();
    private readonly NodeState _state;
    private readonly StringWriter _log = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Peer> _peers = [];
    private PeerPullRequests? _held;

    public RepoWatchShareTests()
    {
        _repos = new SeededRepos(_root);
        _clock.Freeze();
        _state = new NodeState(new InMemoryJournal(), _clock);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _repos.Dispose();
        _stop.Dispose();
    }

    private const string Owner = "SharpAstro/";

    private string Seed(string name)
    {
        _repos.Seed(name, remoteUrl: $"https://github.com/SharpAstro/{name}.git", files: new Dictionary<string, string> { [RepoCatalog.MarkerFile] = "# PILOT.md\n" });
        return PathOf(name);
    }

    private string PathOf(string name) => Path.Combine(_root, name);

    // A repo name on the given phase of the three-pass cycle, so a test knows which pass reads it.
    private static string NameOnPhase(int phase) =>
        Enumerable.Range(0, 1000).Select(i => $"repo{i}").First(n => RepoWatch.PhaseOf(Owner + n, 3) == phase);

    /// <summary>A peer whose PR row says it tracks the repos, and which answers the reads it is given.</summary>
    private sealed class Peer(string name, DateTimeOffset now, string[] repos) : IFleetPeer
    {
        public List<string[]> Asks { get; } = [];

        public Dictionary<string, RepoGitHubRead> Reads { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Null: answers none (an older node); an exception: the ask fails; a task: the answer is awaited.</summary>
        public Func<CancellationToken, Task<RepoGitHubRead[]?>>? Override { get; set; }

        public bool NoAnswer { get; set; }

        /// <summary>Whether the peer's row says it flies a flight in its repos.</summary>
        public bool Flying { get; set; }

        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasGrant => true;

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new FleetLoad(null, [], PullRequests: new PullRequestsRow { ReadAt = now, RepoReads = [.. repos.Select(r => new PullRequestRepoRead(r, now, name, Flying))] }));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoGitHubRead[]?> RepoGitHubReadsAsync(IReadOnlyCollection<string> asked, CancellationToken cancellationToken)
        {
            Asks.Add([.. asked]);
            if (Override is { } custom)
            {
                return custom(cancellationToken);
            }
            return Task.FromResult<RepoGitHubRead[]?>(NoAnswer ? null : [.. asked.Select(r => Reads.GetValueOrDefault(r)).OfType<RepoGitHubRead>()]);
        }
    }

    private sealed class ListFleet(List<Peer> peers) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => peers;
    }

    private Peer AddPeer(string name, params string[] repoNames)
    {
        var peer = new Peer(name, _clock.GetUtcNow(), [.. repoNames.Select(n => Owner + n)]);
        _peers.Add(peer);
        return peer;
    }

    // The peers' PR rows come from a stream the cache follows; wait for each by the cache's own change event, never by polling.
    private async Task FollowAsync()
    {
        var fleet = new ListFleet(_peers);
        _held = new PeerPullRequests(() => fleet, _clock, pace: () => TimeSpan.FromHours(1)) { Backoff = TimeSpan.FromHours(1), Rescan = TimeSpan.FromHours(1) };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool All() => _peers.All(p => _held.RowOf(p.Name) is not null);
        _held.Changed += () =>
        {
            if (All())
            {
                ready.TrySetResult();
            }
        };
        _held.Follow(_stop.Token);
        if (All())
        {
            ready.TrySetResult();
        }
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    private RepoWatch Watch(TimeSpan? budget = null) =>
        new(_state, new RepoCatalog(_state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), _repos.Planes(), _github, _clock)
        {
            IssuesOff = new(_clock),
            Machine = "DE1",
            Parallelism = 1,
            Fleet = () => new ListFleet(_peers),
            Held = _held,
            AskBudget = budget ?? TimeSpan.FromSeconds(8),
            Error = _log,
        };

    private RepoGitHubRead PeerRead(string name, TimeSpan? age = null, TimeSpan? prioritiesAge = null, params RepoGitHubIssue[] issues)
    {
        var at = _clock.GetUtcNow() - (age ?? TimeSpan.FromMinutes(1));
        return new RepoGitHubRead
        {
            Repo = Owner + name,
            ReadAt = at,
            PrioritiesReadAt = _clock.GetUtcNow() - (prioritiesAge ?? age ?? TimeSpan.FromMinutes(1)),
            Machine = "AA1",
            Issues = issues.Length > 0 ? issues : [new RepoGitHubIssue { Number = 7, Title = "from the peer", Milestone = "M1", Labels = ["bug"], Priority = IssuePriority.High, CreatedAt = at, UpdatedAt = at }],
            Milestones = [new RepoGitHubMilestone { Number = 1, Title = "M1", OpenIssues = 1 }],
            Ideas = [new RepoGitHubIssue { Number = 3, Title = "an idea", Milestone = IdeaIds.Milestone, CreatedAt = at, UpdatedAt = at }],
        };
    }

    private void NothingReadOnGitHub(string name)
    {
        var path = PathOf(name);
        _github.MilestoneListsOf.GetValueOrDefault(path).ShouldBe(0, "no Ideas list");
        _github.OpenMilestoneListsOf.GetValueOrDefault(path).ShouldBe(0, "no milestones read");
        _github.OpenIssueListsOf.GetValueOrDefault(path).ShouldBe(0, "no open-issue list");
    }

    private void ReadOnGitHub(string name)
    {
        var path = PathOf(name);
        _github.MilestoneListsOf.GetValueOrDefault(path).ShouldBe(1);
        _github.OpenMilestoneListsOf.GetValueOrDefault(path).ShouldBe(1);
        _github.OpenIssueListsOf.GetValueOrDefault(path).ShouldBe(1);
    }

    [Fact]
    public async Task APeerReadersReadIsUsedAsTheNodesOwnAndNotReadAgain()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        peer.Reads[Owner + name] = PeerRead(name);
        await FollowAsync();

        var status = (await Watch().RefreshAsync(Ct)).Single();

        peer.Asks.ShouldBe([[Owner + name]]);
        NothingReadOnGitHub(name);
        _state.Issues().Where(i => i.Repo == name).Select(i => i.Number).ShouldBe([7]);
        _state.Milestones().Where(m => m.Repo == name).Select(m => m.Title).ShouldBe(["M1"]);
        status.Ideas.Select(i => i.Title).ShouldBe(["an idea"]);
        status.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task ATakenReadReachesOpenIssuesOfAndKeepsItsReaderAndTimes()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        var read = PeerRead(name, age: TimeSpan.FromMinutes(4));
        peer.Reads[Owner + name] = read;
        await FollowAsync();
        var watch = Watch();

        var status = (await watch.RefreshAsync(Ct)).Single();

        watch.OpenIssuesOf(PathOf(name)).ShouldNotBeNull().Issues.Select(i => i.Number).ShouldBe([7], "FollowUpSweep and DesignSync list nothing");
        watch.OpenIssuesOf(PathOf(name)).ShouldNotBeNull().At.ShouldBe(read.ReadAt, "as old as its reader made it");
        var kept = watch.RawReadsOf([Owner + name]).ShouldHaveSingleItem();
        kept.Machine.ShouldBe("AA1", "the reader");
        kept.ReadAt.ShouldBe(read.ReadAt, "never passed on as fresher than it is");
        kept.PrioritiesReadAt.ShouldBe(read.PrioritiesReadAt);
        status.GitHubReadAt.ShouldBe(read.ReadAt);
    }

    [Fact]
    public async Task TheSweepsRunOnATakenReadsIssues()
    {
        var name = NameOnPhase(0);
        var path = Seed(name);
        var own = PilotMarks.NodeLabel("DE1");
        var peer = AddPeer("AA1", name);
        peer.Reads[Owner + name] = PeerRead(name, issues: new RepoGitHubIssue { Number = 5, Title = "stale label", Labels = [own, "bug"] });
        _github.SetIssueLabels(5, own, "bug");
        await FollowAsync();

        await Watch().RefreshAsync(Ct);

        // The node-label sweep took this node's label off an issue no flight of this node is on, from the peer's list.
        _github.IssueLabels[5].ContainsKey(own).ShouldBeFalse();
        NothingReadOnGitHub(name);
        path.ShouldNotBeNull();
    }

    [Fact]
    public async Task TheHoldAndClosedIssueSweepsRunOnATakenRead()
    {
        var name = NameOnPhase(0);
        var path = Seed(name);
        _github.Issues[9] = "held";
        _github.SetIssueLabels(9, PilotMarks.Hold);
        _state.PutFlight(new FlightRow
        {
            Code = "SHR1", Repo = name, RepoPath = path, Issue = 9, Branch = "flight/shr1", Worktree = Path.Combine(path, ".claude", "worktrees", "shr1"),
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        var peer = AddPeer("AA1", name);
        peer.Reads[Owner + name] = PeerRead(name, issues: new RepoGitHubIssue { Number = 9, Title = "held", Labels = [PilotMarks.Hold] });
        // Both fly in the repo, so the lowest name reads it: the peer, AA1.
        peer.Flying = true;
        await FollowAsync();

        await Watch().RefreshAsync(Ct);

        _state.Flights().Single(f => f.Code == "SHR1").OnHold.ShouldNotBeNull("the hold label in the taken read held the flight");
        NothingReadOnGitHub(name);
    }

    [Fact]
    public async Task APeerIsAskedOncePerPassForAllTheReposLeftToIt()
    {
        var names = new[] { NameOnPhase(0), Enumerable.Range(0, 1000).Select(i => $"repo{i}").First(n => RepoWatch.PhaseOf(Owner + n, 3) == 0 && n != NameOnPhase(0)) };
        foreach (var name in names)
        {
            Seed(name);
        }
        var peer = AddPeer("AA1", names);
        foreach (var name in names)
        {
            peer.Reads[Owner + name] = PeerRead(name);
        }
        await FollowAsync();

        await Watch().RefreshAsync(Ct);

        peer.Asks.Count.ShouldBe(1);
        peer.Asks[0].Order().ShouldBe([.. names.Select(n => Owner + n).Order()]);
        foreach (var name in names)
        {
            NothingReadOnGitHub(name);
        }
    }

    [Fact]
    public async Task ThisNodeReadsTheRepoItselfWhenItIsTheReader()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("ZZ1", name);
        peer.Reads[Owner + name] = PeerRead(name);
        await FollowAsync();

        await Watch().RefreshAsync(Ct);

        peer.Asks.ShouldBeEmpty("DE1 has the lower name");
        ReadOnGitHub(name);
    }

    [Fact]
    public async Task ThisNodeReadsItselfWhenThePeerHasNoRowBecauseItIsAwayOrItsStreamIsDown()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        peer.Reads[Owner + name] = PeerRead(name);
        // No FollowAsync: the cache holds no row of the peer, as for an away peer or one whose stream is down.

        await Watch().RefreshAsync(Ct);

        peer.Asks.ShouldBeEmpty();
        ReadOnGitHub(name);
    }

    [Fact]
    public async Task ThisNodeReadsItselfWhenThePeerFailsTheAskAndSaysSo()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        peer.Override = _ => Task.FromException<RepoGitHubRead[]?>(new HttpRequestException("connection refused"));
        await FollowAsync();

        (await Watch().RefreshAsync(Ct)).Single().Errors.ShouldBeEmpty("a failed ask is no error of the repo");

        ReadOnGitHub(name);
        _log.ToString().ShouldContain("AA1");
    }

    [Fact]
    public async Task ThisNodeReadsItselfWhenThePeerAnswersNoneOr404OrLacksTheRepo()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        peer.NoAnswer = true;
        await FollowAsync();
        await Watch().RefreshAsync(Ct);
        ReadOnGitHub(name);
        peer.Asks.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ThisNodeReadsItselfWhenThePeerHasNoWholeReadOfTheRepo()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        await FollowAsync();
        await Watch().RefreshAsync(Ct);
        ReadOnGitHub(name);
        peer.Asks.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ThisNodeReadsItselfWhenThePeerDoesNotAnswerWithinTheBudget()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        peer.Override = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };
        await FollowAsync();

        await Watch(budget: TimeSpan.FromMilliseconds(30)).RefreshAsync(Ct);

        ReadOnGitHub(name);
        _log.ToString().ShouldContain("did not give its GitHub reads");
    }

    [Fact]
    public async Task ThisNodeReadsItselfWhenThePeersReadIsPastTheBound()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        peer.Reads[Owner + name] = PeerRead(name, age: TimeSpan.FromMinutes(19));
        await FollowAsync();

        await Watch().RefreshAsync(Ct);

        ReadOnGitHub(name);
    }

    [Fact]
    public async Task ARepoThisNodeFliesInTakesOnlyAReadYoungerThanOnePass()
    {
        // A peer that flies in it too and has the lower name reads it; this node flies in it as well, so its bound is one pass plus the live interval.
        var name = NameOnPhase(0);
        var path = Seed(name);
        _state.PutFlight(new FlightRow
        {
            Code = "SHR2", Repo = name, RepoPath = path, Issue = 1, Branch = "flight/shr2", Worktree = Path.Combine(path, ".claude", "worktrees", "shr2"),
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        _github.Issues[1] = "flying";
        var peer = AddPeer("AA1", name);
        peer.Flying = true;
        peer.Reads[Owner + name] = PeerRead(name, age: TimeSpan.FromMinutes(9));
        await FollowAsync();

        await Watch().RefreshAsync(Ct);

        ReadOnGitHub(name);
    }

    [Fact]
    public async Task ThisNodeReadsItselfWhenThePeersReadIsOlderThanItsOwn()
    {
        var name = Enumerable.Range(0, 1000).Select(i => $"repo{i}").First(n => RepoWatch.PhaseOf(Owner + n, 3) == 1);
        Seed(name);
        var peer = AddPeer("AA1", name);
        await FollowAsync();
        var watch = Watch();
        await watch.RefreshAsync(Ct);           // pass 0: the peer has no read, so this node reads (its own read at t0)
        ReadOnGitHub(name);
        var own = watch.RawReadsOf([Owner + name]).ShouldHaveSingleItem().ReadAt;
        _clock.Advance(watch.Interval);
        peer.Reads[Owner + name] = PeerRead(name, age: watch.Interval + TimeSpan.FromMinutes(1));   // older than t0

        await watch.RefreshAsync(Ct);           // pass 1: due on its phase

        peer.Reads[Owner + name].ReadAt.ShouldBeLessThan(own);
        _github.OpenIssueListsOf.GetValueOrDefault(PathOf(name)).ShouldBe(2, "read here again");
    }

    [Fact]
    public async Task ARepoDueAgainTakesThePeersNewerRead()
    {
        var name = Enumerable.Range(0, 1000).Select(i => $"repo{i}").First(n => RepoWatch.PhaseOf(Owner + n, 3) == 1);
        Seed(name);
        var peer = AddPeer("AA1", name);
        await FollowAsync();
        var watch = Watch();
        await watch.RefreshAsync(Ct);
        _clock.Advance(watch.Interval);
        peer.Reads[Owner + name] = PeerRead(name, age: TimeSpan.FromSeconds(1));

        await watch.RefreshAsync(Ct);

        _github.OpenIssueListsOf.GetValueOrDefault(PathOf(name)).ShouldBe(1, "only the first pass read it");
        watch.RawReadsOf([Owner + name]).Single().Machine.ShouldBe("AA1");
    }

    [Fact]
    public async Task AnExplicitRefreshReadsTheRepoItself()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        peer.Reads[Owner + name] = PeerRead(name);
        await FollowAsync();

        await Watch().RefreshAsync(Ct, strict: true);

        peer.Asks.ShouldBeEmpty();
        ReadOnGitHub(name);
    }

    [Fact]
    public async Task ThisNodeReadsItselfWhenItsPrioritiesWereReadBeforeAPrioritySetHere()
    {
        var name = NameOnPhase(0);
        var path = Seed(name);
        var peer = AddPeer("AA1", name);
        peer.Reads[Owner + name] = PeerRead(name, age: TimeSpan.FromMinutes(1), prioritiesAge: TimeSpan.FromMinutes(5));
        await FollowAsync();
        GhCli.Priorities.Drop(path, _clock.GetUtcNow() - TimeSpan.FromMinutes(2));

        await Watch().RefreshAsync(Ct);

        ReadOnGitHub(name);
    }

    [Fact]
    public async Task APeersIssuesOffAnswerIsRecordedAndTheRepoReadsNothing()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var peer = AddPeer("AA1", name);
        peer.Reads[Owner + name] = new RepoGitHubRead { Repo = Owner + name, ReadAt = _clock.GetUtcNow() - TimeSpan.FromMinutes(1), IssuesOff = true, Machine = "AA1" };
        await FollowAsync();
        var watch = Watch();

        await watch.RefreshAsync(Ct);

        NothingReadOnGitHub(name);
        watch.OpenIssuesOf(PathOf(name)).ShouldNotBeNull().Issues.ShouldBeEmpty();
        _state.Issues().Where(i => i.Repo == name).ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepoWithNoFleetIsReadHereAsBefore()
    {
        var name = NameOnPhase(0);
        Seed(name);
        var watch = new RepoWatch(_state, new RepoCatalog(_state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), _repos.Planes(), _github, _clock)
        {
            IssuesOff = new(_clock), Machine = "DE1", Parallelism = 1,
        };

        await watch.RefreshAsync(Ct);

        ReadOnGitHub(name);
    }
}
