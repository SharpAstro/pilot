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
}
