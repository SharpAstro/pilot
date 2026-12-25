using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The merged-hold card waits out a grace after GitHub first says the wait is done (#2139: PIL2128c2 rang 8 seconds after a merge and the card
/// closed itself a minute later, as the landing lifted the hold). Fake-only: rows are put directly, so no git runs.
/// </summary>
public sealed class MergedHoldGraceTests
{
    private const string PilotPath = "D:/src/pilot";

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero));
    private readonly NodeState _state;
    private readonly FakeGitHub _github = new();
    private readonly FlightCommander _flights;
    private int _asked;

    public MergedHoldGraceTests()
    {
        _github.OnCall = _ =>
        {
            _asked++;
            return Task.CompletedTask;
        };
        _state = new NodeState(new InMemoryJournal(), _clock);
        _flights = new FlightCommander(_state, new Planes(new GitCli()), _clock, null, _github) { Machine = "SE1" };
        _state.PutFlight(Flight("PIL2", 2, FlightState.Held) with { Connections = ["PIL1"] });
        _state.PutFlight(Flight("PIL1", 1, FlightState.Flying) with { PullRequest = 5 });
    }

    private FlightRow Flight(string code, int issue, FlightState state) => new()
    {
        Code = code, Repo = "pilot", RepoPath = PilotPath, Issue = issue, Branch = Planes.BranchOf(code), Worktree = $"{PilotPath}/.claude/worktrees/{code}",
        Base = "origin/main", State = state, CreatedAt = _clock.Now,
    };

    private CardRow[] Cards => [.. _state.Cards(openOnly: true).Where(c => c.Kind == FlightCommander.MergedHoldKind)];

    private FlightRow Row(string code) => _state.Flights().First(f => f.Code == code);

    private void Merged() => _github.PrOfBranchIn(PilotPath, "flight/pil1", GhAnswers.PullRequestByBranch("merged", 5, "head", "https://github.com/x/r/pull/5"));

    private Task LookAsync() => _flights.LookAtPeerConnectionsAsync(Ct);

    private async Task LookAfterAsync(TimeSpan time)
    {
        _clock.Now += time;
        await LookAsync();
    }

    /// <summary>The first look sees the connection; the second is the first past <see cref="FlightCommander.MergedHoldAfter"/>.</summary>
    private async Task LookPastTheBoundAsync()
    {
        await LookAsync();
        await LookAfterAsync(FlightCommander.MergedHoldAfter + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task TheFirstLookThatFindsTheWaitDoneRingsNothing()
    {
        Merged();

        await LookPastTheBoundAsync();

        Cards.ShouldBeEmpty();
    }

    [Fact]
    public async Task LooksInsideTheGraceRingNothingAndAskGitHubNothingMore()
    {
        Merged();
        await LookPastTheBoundAsync();
        var asked = _asked;
        asked.ShouldBeGreaterThan(0);

        for (var i = 0; i < 4; i++)
        {
            await LookAfterAsync(TimeSpan.FromMinutes(1));
        }

        Cards.ShouldBeEmpty();
        _asked.ShouldBe(asked);
    }

    [Fact]
    public async Task AHoldThatLiftsInsideTheGraceNeverRings()
    {
        Merged();
        await LookPastTheBoundAsync();

        _state.PutFlight(Row("PIL1") with { State = FlightState.Landed, LandedAt = _clock.Now });
        (await _flights.ReleaseLandedConnectionsAsync(Ct)).ShouldBe(1);
        Row("PIL2").State.ShouldBe(FlightState.Flying);
        await LookAfterAsync(FlightCommander.MergedHoldGrace);
        await LookAfterAsync(FlightCommander.MergedHoldGrace);

        _state.Cards().ShouldNotContain(c => c.Kind == FlightCommander.MergedHoldKind);
    }

    [Fact]
    public async Task AHoldStillThereOnceTheGraceIsOverRingsOneCard()
    {
        Merged();
        await LookPastTheBoundAsync();

        await LookAfterAsync(FlightCommander.MergedHoldGrace);
        await LookAfterAsync(TimeSpan.FromMinutes(1));

        var card = Cards.ShouldHaveSingleItem();
        card.Title.ShouldBe("PIL2 has been held 2 h 06 m on PIL1, whose PR #5 merged");
        card.Choices.Select(c => c.Label).ShouldBe(["Disconnect PIL2 from PIL1"]);
        _state.Cards().Count(c => c.Kind == FlightCommander.MergedHoldKind).ShouldBe(1);
    }

    [Fact]
    public async Task TimeTheMachineSleptDoesNotRunTheGraceOut()
    {
        Merged();
        await LookPastTheBoundAsync();

        _state.PutSlept(new SleptSpan(_clock.Now, _clock.Now + TimeSpan.FromHours(1)));
        await LookAfterAsync(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));

        Cards.ShouldBeEmpty();
        await LookAfterAsync(FlightCommander.MergedHoldGrace);
        Cards.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnIssueClosedWaitsOutTheSameGrace()
    {
        _github.CloseOnGitHub(PilotPath, 1);

        await LookPastTheBoundAsync();
        Cards.ShouldBeEmpty();
        await LookAfterAsync(FlightCommander.MergedHoldGrace);

        Cards.ShouldHaveSingleItem().Title.ShouldContain("issue #1 closed");
    }

    [Fact]
    public async Task AnIssueReopenedBeforeTheSecondAskRingsNothing()
    {
        _github.CloseOnGitHub(PilotPath, 1);
        await LookPastTheBoundAsync();
        var asked = _asked;

        _github.IssuesClosedOnGitHub.Clear();
        await LookAfterAsync(FlightCommander.MergedHoldGrace);
        _asked.ShouldBeGreaterThan(asked);
        Cards.ShouldBeEmpty();

        // Closed again: a fresh grace starts with the next ask that says so, so it rings nothing on that look.
        _github.CloseOnGitHub(PilotPath, 1);
        await LookAfterAsync(FlightCommander.MergedHoldRecheck);
        Cards.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedReadAtTheSecondAskDoesNotRestartTheGrace(bool thePrRead)
    {
        _github.CloseOnGitHub(PilotPath, 1);
        await LookPastTheBoundAsync();

        // The PR read throws, or the issue read cannot say.
        if (thePrRead)
        {
            _github.PrFails = "gh could not reach GitHub";
        }
        else
        {
            _github.IssueUnreadable = true;
        }
        var asked = _asked;
        await LookAfterAsync(FlightCommander.MergedHoldGrace);
        _asked.ShouldBeGreaterThan(asked);
        Cards.ShouldBeEmpty();

        _github.PrFails = null;
        _github.IssueUnreadable = false;
        await LookAfterAsync(FlightCommander.MergedHoldRecheck);

        Cards.ShouldHaveSingleItem().Title.ShouldContain("issue #1 closed");
    }

    [Fact]
    public async Task APeerWaitWaitsOutTheSameGrace()
    {
        var wait = new PeerConnection { Code = "SDL9", Node = "DE1", Since = _clock.Now, Issue = 9, Branch = "flight/sdl9", Repo = "pilot" };
        _state.PutFlight(Row("PIL2") with { Connections = [], PeerConnections = [wait] });
        var peer = new MergedHoldCrossRepoTests.FakePeer("DE1") { Flights = [Flight("SDL9", 9, FlightState.Flying)] };
        var fleet = new MergedHoldCrossRepoTests.FakeFleet();
        fleet.Peers.Add(peer);
        _flights.Fleet = fleet;
        _github.CloseOnGitHub(PilotPath, 9);

        await LookPastTheBoundAsync();
        Cards.ShouldBeEmpty();
        await LookAfterAsync(FlightCommander.MergedHoldGrace);

        Cards.ShouldHaveSingleItem().Title.ShouldContain("issue #9 closed");
    }
}
