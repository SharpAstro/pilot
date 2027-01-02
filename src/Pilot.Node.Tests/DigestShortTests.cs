using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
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

    private static readonly DateTimeOffset Reset = Start.AddHours(3);

    // One read of the server as the node's usage reader takes it, a minute after the last: the reader raises the lines the digest reads.
    private void Read(UsageReader reader, double used, DateTimeOffset reset)
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        reader.Read(new UsageRow { FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = reset }, ReadAt = _time.GetUtcNow(), Source = "server" });
    }

    private UsageReader Reader() => new(_state, "no-rate-limits-file", _time);

    private string UsageLine(int percent, DateTimeOffset reset) =>
        $"- 5-hour usage reached {percent}% in the window ending {TimeZoneInfo.ConvertTime(reset, _time.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture)}";

    private string[] Handled() => [.. Lines().SkipWhile(l => l != "Handled:").Skip(1).TakeWhile(l => l.StartsWith("- ", StringComparison.Ordinal))];

    [Fact]
    public void AFiveHourWindowReadUpToFullIsOneLineWithItsHighestFigureAndReset()
    {
        var reader = Reader();
        _state.RaiseCard(CardBin.Handled, "merge-queued", "flight/PIL1", "PIL1's PR #1 was queued", "detail");
        for (var used = 91; used <= 100; used++)
        {
            // The status line writes a window's reset to the second, the server to the minute: one window all the same.
            Read(reader, used, Reset.AddSeconds(used % 2));
        }
        for (var i = 2; i <= 7; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            _state.RaiseCard(CardBin.Handled, "line", $"flight/PIL{i}", $"Line {i}", "detail");
        }

        Handled().ShouldBe(["- PIL1's PR #1 was queued", UsageLine(100, Reset), "- Line 2", "- Line 3", "- Line 4", "- Line 5", "- Line 6", "- Line 7"]);
        Detail().ShouldNotContain("more (pilot cards --all)");
    }

    [Fact]
    public void AWindowThatFellBackUnderTheLimitStillSaysItsHighestFigure()
    {
        var reader = Reader();
        Read(reader, 95, Reset);
        Read(reader, 40, Reset);

        Handled().ShouldBe([UsageLine(95, Reset)]);
        // The highest figure is the window's, also when it was read before this digest's stretch.
        new Digest(_state, _time).Compose(Start.AddMinutes(1), Start.AddHours(1)).Detail.ShouldContain(UsageLine(95, Reset));
    }

    [Fact]
    public void TwoFiveHourWindowsAreTwoLines()
    {
        var reader = Reader();
        Read(reader, 92, Reset);
        Read(reader, 97, Reset.AddHours(5));

        Handled().ShouldBe([UsageLine(92, Reset), UsageLine(97, Reset.AddHours(5))]);
    }

    [Fact]
    public void AUsageCardFromBeforeItsCauseIsListedByItsTitle()
    {
        const string title = "5-hour usage is at 91%; it resets at 23:20";
        _state.RaiseCard(CardBin.Handled, UsageReader.HighKind, Verbs.NodeTarget, title, "detail");
        _state.RaiseCard(CardBin.Handled, UsageReader.HighKind, Verbs.NodeTarget, title, "detail");

        Handled().ShouldBe([$"- {title} (2 times)"]);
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
