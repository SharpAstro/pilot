using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A flight's doing line in <c>pilot status</c> and <c>pilot repos</c> (pilot #1854), plain and markdown, whole and never cut.</summary>
public sealed class DoingCliTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 14, 5, 0, TimeSpan.Zero);

    private const string LongLine = "Writing the follower tests for the doing line, then running the Release build and the whole check over the plane before the review";

    private static FlightRow Flight(string code, FlightDoing? doing) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r", Issue = 1854, Title = "Show a summary", Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"/r/w/{code}",
        Base = "origin/main", State = FlightState.Flying, CreatedAt = At, Doing = doing,
    };

    private static FlightDoing Doing(string text = LongLine) => new() { Text = text, At = At, Model = "haiku", Tokens = 1000, Fingerprint = "f" };

    private static SnapshotEvent Snapshot(params FlightRow[] flights) => new()
    {
        Seq = 1, At = At, Stream = "s", Notes = [], Sessions = [], Flights = flights,
    };

    private static RepoStatus Repo(params string?[] flights) => new()
    {
        Name = "pilot", Path = "/r", Tracked = true, Branch = "main", Flights = flights.Length,
        Worktrees = [.. flights.Select((f, i) => new WorktreeStatus { Path = $"/r/w/{i}", Branch = $"flight/{f?.ToLowerInvariant()}", Flight = f })],
    };

    [Fact]
    public void StatusPrintsTheLineWholeUnderThePlaneLine()
    {
        var text = PilotCommand.Status(Snapshot(Flight("PIL1", Doing())), zone: TimeZoneInfo.Utc, now: At.AddHours(1));
        var lines = text.ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd()).ToList();
        var plane = lines.FindIndex(l => l.StartsWith("  plane /r/w/PIL1", StringComparison.Ordinal));
        plane.ShouldBeGreaterThanOrEqualTo(0);
        lines[plane + 1].ShouldBe($"  doing: {LongLine} (written 14:05)");
    }

    [Fact]
    public void ALineOfAnEarlierDaySaysTheDay()
    {
        var snapshot = Snapshot(Flight("PIL1", Doing()));
        var next = At.AddHours(12);
        PilotCommand.Status(snapshot, zone: TimeZoneInfo.Utc, now: next).ShouldContain($"doing: {LongLine} (written Tue 1 Dec 14:05)");
        StatusMarkdown.Build(snapshot, zone: TimeZoneInfo.Utc, now: next).ShouldContain("(written Tue 1 Dec 14:05)");
        PilotCommand.Repos([Repo("PIL1")], all: false, snapshot.Flights, TimeZoneInfo.Utc, next).ShouldContain("(written Tue 1 Dec 14:05)");
        ReposMarkdown.Build([Repo("PIL1")], all: false, snapshot.Flights, TimeZoneInfo.Utc, next).ShouldContain("(written Tue 1 Dec 14:05)");
    }

    [Fact]
    public void StatusMarkdownSaysTheSameAsALineOfItsOwn()
    {
        var text = StatusMarkdown.Build(Snapshot(Flight("PIL1", Doing())), zone: TimeZoneInfo.Utc, now: At.AddHours(1));
        text.ReplaceLineEndings("\n").Split('\n').ShouldContain($"doing: {LongLine} (written 14:05)");
    }

    [Fact]
    public void AFlightWithNoLinePrintsNothing()
    {
        var snapshot = Snapshot(Flight("PIL1", null));
        PilotCommand.Status(snapshot, zone: TimeZoneInfo.Utc).ShouldNotContain("doing:");
        StatusMarkdown.Build(snapshot, zone: TimeZoneInfo.Utc).ShouldNotContain("doing:");
    }

    [Fact]
    public void ReposPrintsTheLineUnderTheWorktreeOfAFlightThatHasOne()
    {
        var flights = new[] { Flight("PIL1", Doing()), Flight("PIL2", null) };
        var text = PilotCommand.Repos([Repo("PIL1", "PIL2", null)], all: false, flights, TimeZoneInfo.Utc, At.AddHours(1));
        var lines = text.ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd()).ToList();
        var first = lines.FindIndex(l => l.Contains("worktree flight/pil1", StringComparison.Ordinal));
        lines[first + 1].ShouldBe($"        doing: {LongLine} (written 14:05)");
        lines[first + 2].ShouldContain("worktree flight/pil2");
        lines[first + 3].ShouldNotContain("doing:");
        text.Split("doing:").Length.ShouldBe(2);
    }

    [Fact]
    public void ReposMarkdownHasADoingColumnWhereAWorktreeFlightHasALine()
    {
        var flights = new[] { Flight("PIL1", Doing()), Flight("PIL2", null) };
        var text = ReposMarkdown.Build([Repo("PIL1", "PIL2")], all: false, flights, TimeZoneInfo.Utc, At.AddHours(1)).ReplaceLineEndings("\n");
        text.ShouldContain("| Worktree | Flight | Doing | State | Files | Diff | Path |");
        text.ShouldContain($"| PIL1 | {LongLine} (written 14:05) | clean |");
        text.ShouldContain("| PIL2 |  | clean |");
    }

    [Fact]
    public void ReposMarkdownKeepsItsTableWhenNoFlightHasALine()
    {
        var text = ReposMarkdown.Build([Repo("PIL1")], all: false, [Flight("PIL1", null)], TimeZoneInfo.Utc);
        text.ShouldContain("| Worktree | Flight | State | Files | Diff | Path |");
        text.ShouldNotContain("Doing");
    }
}
