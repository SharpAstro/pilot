using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The merged-hold sweep asks GitHub about a local connection in the waited-for flight's own repo, not the held flight's (#1978: PIL1443 rang as
/// "SDL244's issue #244 closed" because pilot#244 is closed, while SdlVulkan.Renderer#244 is open). Fake-only: rows are put directly, so no git runs.
/// </summary>
public sealed class MergedHoldCrossRepoTests
{
    private const string PilotPath = "D:/src/pilot";
    private const string SdlPath = "D:/src/SdlVulkan.Renderer";

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero));
    private readonly NodeState _state;
    private readonly FakeGitHub _github = new();
    private readonly FlightCommander _flights;

    public MergedHoldCrossRepoTests()
    {
        _state = new NodeState(new InMemoryJournal(), _clock);
        _flights = new FlightCommander(_state, new Planes(new GitCli()), _clock, null, _github) { Machine = "SE1" };
        _state.PutFlight(new FlightRow
        {
            Code = "PIL1443", Repo = "pilot", RepoPath = PilotPath, Issue = 1443, Branch = "flight/pil1443", Worktree = $"{PilotPath}/.claude/worktrees/pil1443",
            Base = "origin/main", State = FlightState.Held, Connections = ["SDL244"], CreatedAt = _clock.Now,
        });
        _state.PutFlight(new FlightRow
        {
            Code = "SDL244", Repo = "SdlVulkan.Renderer", RepoPath = SdlPath, Issue = 244, Branch = "flight/sdl244", Worktree = $"{SdlPath}/.claude/worktrees/sdl244",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = _clock.Now,
        });
    }

    private CardRow[] Cards => [.. _state.Cards(openOnly: true).Where(c => c.Kind == FlightCommander.MergedHoldKind)];

    private async Task SweepPastTheBoundAsync()
    {
        await _flights.LookAtPeerConnectionsAsync(Ct);
        _clock.Now += FlightCommander.MergedHoldAfter + TimeSpan.FromMinutes(1);
        await _flights.LookAtPeerConnectionsAsync(Ct);
        _clock.Now += FlightCommander.MergedHoldGrace;
        await _flights.LookAtPeerConnectionsAsync(Ct);
    }

    private static PullRequest Merged(int number) => GhAnswers.PullRequestByBranch("merged", number, "head", $"https://github.com/x/r/pull/{number}");

    [Fact]
    public async Task AnIssueNumberClosedOnlyInTheHeldFlightsRepoRingsNothing()
    {
        _github.CloseOnGitHub(PilotPath, 244);

        await SweepPastTheBoundAsync();

        Cards.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnIssueClosedInTheWaitedForRepoRingsOneCardNamingThatRepo()
    {
        _github.CloseOnGitHub(SdlPath, 244);

        await SweepPastTheBoundAsync();
        await _flights.LookAtPeerConnectionsAsync(Ct);

        var card = Cards.ShouldHaveSingleItem();
        card.Title.ShouldContain("SdlVulkan.Renderer#244");
        card.Detail.ShouldNotBeNull().ShouldContain("SdlVulkan.Renderer#244");
        card.Title.ShouldNotContain("issue #244");
        card.Detail.ShouldNotContain("issue #244");
        card.Choices.Select(c => c.Label).ShouldBe(["Disconnect PIL1443 from SDL244"]);
    }

    [Fact]
    public async Task APrOfTheBranchMergedOnlyInTheHeldFlightsRepoRingsNothing()
    {
        _github.PrOfBranchIn(PilotPath, "flight/sdl244", Merged(5));

        await SweepPastTheBoundAsync();

        Cards.ShouldBeEmpty();
    }

    [Fact]
    public async Task APrOfTheBranchMergedInTheWaitedForRepoRingsACardNamingThatRepo()
    {
        _github.PrOfBranchIn(SdlPath, "flight/sdl244", Merged(5));

        await SweepPastTheBoundAsync();

        var card = Cards.ShouldHaveSingleItem();
        card.Title.ShouldContain("PR SdlVulkan.Renderer#5 merged");
    }

    // A wait for a flight of another node in another repo (#1978): asked in that flight's repo, whatever node answers.

    private static PeerConnection SdlNine(string? repo = "SdlVulkan.Renderer") => new()
    {
        Code = "SDL9", Node = "DE1", Since = new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero), Issue = 9, Branch = "flight/sdl9", Repo = repo,
    };

    private void HoldOnPeer(PeerConnection wait, CrossRepoFollowUp[]? followUps = null)
    {
        _state.PutFlight(_state.Flights().First(f => f.Code == "PIL1443") with { Connections = [], PeerConnections = [wait], RepoFollowUps = followUps ?? [] });
    }

    private FlightRow Held => _state.Flights().First(f => f.Code == "PIL1443");

    [Fact]
    public async Task ASilentNodesWaitForAnotherRepoIsKeptWhileTheIssueIsClosedOnlyInTheHeldFlightsRepo()
    {
        HoldOnPeer(SdlNine());
        _flights.Fleet = new FakeFleet();
        _github.CloseOnGitHub(PilotPath, 9);

        await SweepPastTheBoundAsync();

        Held.PeerConnections.ShouldHaveSingleItem();
        Held.State.ShouldBe(FlightState.Held);
        Cards.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASilentNodesWaitForAnotherRepoEndsOnceTheIssueIsClosedInThatRepo()
    {
        HoldOnPeer(SdlNine());
        _flights.Fleet = new FakeFleet();
        _github.CloseOnGitHub(SdlPath, 9);

        await _flights.LookAtPeerConnectionsAsync(Ct);

        Held.PeerConnections.ShouldBeEmpty();
    }

    [Fact]
    public async Task AWaitStoredWithoutARepoIsAskedInTheRepoOfTheFollowUpRowNamingItsFlight()
    {
        HoldOnPeer(SdlNine(repo: null), [new CrossRepoFollowUp { Repo = "SharpAstro/SdlVulkan.Renderer", Issue = 9, Title = "t", Flight = "SDL9", Node = "DE1", Package = true }]);
        _flights.Fleet = new FakeFleet();
        _github.CloseOnGitHub(PilotPath, 9);

        await _flights.LookAtPeerConnectionsAsync(Ct);
        Held.PeerConnections.ShouldHaveSingleItem();

        _github.CloseOnGitHub(SdlPath, 9);
        await _flights.LookAtPeerConnectionsAsync(Ct);

        Held.PeerConnections.ShouldBeEmpty();
    }

    private FakeFleet ListingSdlNine()
    {
        var peer = new FakePeer("DE1")
        {
            Flights =
            [
                new FlightRow
                {
                    Code = "SDL9", Repo = "SdlVulkan.Renderer", RepoPath = "E:/other/SdlVulkan.Renderer", Issue = 9, Branch = "flight/sdl9", Worktree = "E:/other/SdlVulkan.Renderer/sdl9",
                    Base = "origin/main", State = FlightState.Flying, CreatedAt = _clock.Now,
                },
            ],
        };
        var fleet = new FakeFleet();
        fleet.Peers.Add(peer);
        return fleet;
    }

    [Fact]
    public async Task AListedFlightOfAnotherRepoRingsNothingWhenTheIssueIsClosedOnlyInTheHeldFlightsRepo()
    {
        HoldOnPeer(SdlNine());
        _flights.Fleet = ListingSdlNine();
        _github.CloseOnGitHub(PilotPath, 9);

        await SweepPastTheBoundAsync();

        Cards.ShouldBeEmpty();
        Held.PeerConnections.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AListedFlightOfAnotherRepoRingsOneCardNamingThatRepoWhenTheIssueIsClosedThere()
    {
        HoldOnPeer(SdlNine());
        _flights.Fleet = ListingSdlNine();
        _github.CloseOnGitHub(SdlPath, 9);

        await SweepPastTheBoundAsync();

        var card = Cards.ShouldHaveSingleItem();
        card.Title.ShouldContain("SdlVulkan.Renderer#9");
        card.Title.ShouldNotContain("issue #9");
    }

    // A repo cloned nowhere on this node cannot be asked: the wait is kept, no card rings, and the waits after it are still looked at.

    private static PeerConnection PilotTen() => new()
    {
        Code = "PIL10", Node = "DE1", Since = new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero), Issue = 10, Branch = "flight/pil10", Repo = "pilot",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWaitForARepoClonedNowhereHereIsKeptAndTheLookGoesOnToTheNextWait(bool listed)
    {
        _state.PutFlight(Held with { Connections = [], PeerConnections = [SdlNine(), PilotTen()] });
        _flights.Fleet = listed ? ListingSdlNine() : new FakeFleet();
        _github.UnclonedRepos.Add("SdlVulkan.Renderer");
        _github.CloseOnGitHub(PilotPath, 10);

        await SweepPastTheBoundAsync();

        Held.PeerConnections.Select(w => w.Code).ShouldBe(["SDL9"]);
        Cards.ShouldBeEmpty();
    }

    internal sealed class FakeFleet : IFleet
    {
        public List<IFleetPeer> Peers { get; } = [];

        IReadOnlyList<IFleetPeer> IFleet.Peers() => [.. Peers];
    }

    internal sealed class FakePeer(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasGrant => true;

        public bool InFleet => true;

        public FlightRow[] Flights { get; init; } = [];

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new NodeInfo
            {
                WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UtcNow,
                DataFolder = "/data", SocketPath = "/sock", Stream = "s",
            });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => Task.FromResult<RepoInfo[]?>([]);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, Flights));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("a peer is only read here, never sent to");
    }
}
