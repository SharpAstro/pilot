using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #713: the digest's Handled list was too long, and it parked lines whose cards were already closed. The same handled line is one line with its
/// count, the list stops at 8, and a failed leg is parked only while its flight is in play and a card about it is still open (or none was raised).
/// </summary>
public sealed class DigestShortTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;

    public DigestShortTests() => _state = new NodeState(new InMemoryJournal(), _time);

    private string Detail() => new Digest(_state, _time).Compose(Start.AddHours(-12), Start.AddHours(1)).Detail;

    private string[] Lines() => [.. Detail().Split('\n').Select(l => l.TrimEnd('\r'))];

    private void Flight(string code, FlightState state) => _state.PutFlight(new FlightRow
    {
        Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = $"flight/{code}", Worktree = $"/r/pilot/{code}", Base = "origin/main",
        State = state, CreatedAt = Start.AddDays(-1),
    });

    private void FailedLeg(string code, string name) =>
        _state.PutLeg(new LegRow { Flight = code, Name = name, Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Failed, Report = $"{name} broke" });

    [Fact]
    public void TheSameHandledLineIsOneLineWithItsCount()
    {
        for (var i = 1; i <= 5; i++)
        {
            _state.RaiseCard(CardBin.Handled, "planner-restarted", $"flight/PIL{i}", "A planner was started afresh", "detail");
        }
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL9", "PIL9's PR #9 was queued", "detail");

        var lines = Lines();

        lines.ShouldContain("- A planner was started afresh (5 times)");
        lines.ShouldContain("- PIL9's PR #9 was queued");
        lines.Count(l => l.Contains("started afresh", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public void TheHandledListStopsAtEightAndCountsTheRest()
    {
        // A minute apart, so the digest's order (oldest first) is Line 1 to Line 12.
        for (var i = 1; i <= 12; i++)
        {
            _state.RaiseCard(CardBin.Handled, "line", $"flight/PIL{i}", $"Line {i}", "detail");
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        var lines = Lines();

        lines.ShouldContain("- Line 8");
        lines.ShouldNotContain("- Line 9");
        lines.ShouldContain("- and 4 more (pilot cards --all)");
    }

    [Fact]
    public void AFailedLegIsParkedOnlyWhileItsFlightIsInPlayAndItsCardIsOpen()
    {
        Flight("PIL1", FlightState.Flying);
        Flight("PIL2", FlightState.Flying);
        Flight("PIL3", FlightState.Landed);
        Flight("PIL4", FlightState.Flying);
        FailedLeg("PIL1", "open");
        FailedLeg("PIL2", "answered");
        FailedLeg("PIL3", "landed");
        FailedLeg("PIL4", "uncarded");
        _state.RaiseCard(CardBin.Ring, "leg-failed", Verbs.LegTarget("PIL1", "open"), "PIL1/open failed", "detail");
        _state.RaiseCard(CardBin.Ring, "leg-failed", Verbs.LegTarget("PIL2", "answered"), "PIL2/answered failed", "detail");
        _state.CloseCardsAbout(Verbs.LegTarget("PIL2", "answered"), "answered", "leg-failed");

        var detail = Detail();

        detail.ShouldContain("- PIL1/open failed: open broke");
        detail.ShouldContain("- PIL4/uncarded failed: uncarded broke");
        detail.ShouldNotContain("PIL2/answered failed:");
        detail.ShouldNotContain("PIL3/landed failed:");
    }
}
