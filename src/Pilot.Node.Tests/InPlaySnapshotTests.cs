using System.Text.Json;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The in-play snapshot (pilot #1723): at SE1's counts (3,330 sessions, 65 flights, 2,631 cards, 2,120 jobs, most ended) a client's whole snapshot is
/// 16.8 MB of mostly finished history, sent about three times a minute. The in-play scope sends what moves; the rest comes when the client asks
/// (SnapshotHistoryTests). The default scope, which an older client and a peer ask, stays as it was.
/// </summary>
public sealed class InPlaySnapshotTests(Xunit.ITestOutputHelper output)
{
    internal sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Set(DateTimeOffset to) => _now = to;
    }

    /// <summary>A sink that applies what it is sent to a mirror, as a client does, and keeps every message.</summary>
    internal sealed class MirrorSink : INodeEventSink
    {
        public NodeMirror Mirror { get; } = new();

        public List<NodeEvent> Events { get; } = [];

        public int Capacity => 100_000;

        public bool TryWrite(byte[] message)
        {
            var nodeEvent = JsonSerializer.Deserialize(message, PilotJsonContext.Default.NodeEvent).ShouldNotBeNull();
            Events.Add(nodeEvent);
            Mirror.Apply(nodeEvent);
            return true;
        }

        public bool TryWriteSnapshot(SnapshotEvent snapshot)
        {
            Events.Add(snapshot);
            Mirror.Apply(snapshot);
            return true;
        }

        public void Overflowed()
        {
        }
    }

    internal const int Sessions = 3330;
    internal const int Flights = 65;
    internal const int FlyingFlights = 5;
    internal const int LiveSessions = 30;
    internal const int OpenCards = 31;
    internal const int ClosedCards = 2600;
    internal const int Jobs = 2120;
    internal const int RunningJobs = 6;

    internal static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    /// <summary>A state at SE1's counts: sessions and jobs and closed cards spread over about 20 days back from <see cref="Now"/>.</summary>
    internal static NodeState BuildSe1State(List<string>? log = null)
    {
        var clock = new Clock(Now);
        var state = new NodeState(new InMemoryJournal(), clock) { StageLog = line => log?.Add(line) };
        for (var i = 0; i < Flights; i++)
        {
            state.PutFlight(new FlightRow
            {
                Code = $"PIL{i}", Repo = "pilot", RepoPath = "/r", Issue = i + 1, Branch = $"flight/pil{i}", Worktree = "/r/w", Base = "main",
                State = i < FlyingFlights ? FlightState.Flying : FlightState.Landed, CreatedAt = Now.AddDays(-30),
            });
        }
        for (var i = 0; i < Sessions; i++)
        {
            var live = i < LiveSessions;
            state.PutSession(new SessionRow
            {
                Id = $"s{i:00000}", SessionId = $"s{i:00000}-0000-4000-8000-000000000000", Name = $"se1-pil{i}-worker", Kind = SessionKind.Background, Cwd = "/work/x",
                Role = SessionRole.Worker, Flight = $"PIL{i % Flights}", ContextTokens = 1_000, ContextWindow = 200_000, SpendWeighted = 0,
                State = live ? (i % 2 == 0 ? SessionState.Working : SessionState.Idle) : SessionState.Ended, Gone = !live,
                StartedAt = Now.AddMinutes(-9 * i - 5), EndedAt = live ? null : Now.AddMinutes(-9 * i),
            });
        }
        for (var i = 0; i < Jobs; i++)
        {
            var ended = Now.AddMinutes(-13 * i);
            var state_ = i < RunningJobs ? (i % 2 == 0 ? JobState.Running : JobState.Queued) : JobState.Succeeded;
            state.PutJob(new JobRow
            {
                Id = $"j{i:00000}", Command = "dotnet test", Cwd = "/repo", State = state_, LogPath = $"/logs/{i}.log", Timeout = TimeSpan.FromMinutes(30),
                StartedAt = ended.AddMinutes(-3), EndedAt = state_ is JobState.Running or JobState.Queued ? null : ended,
            });
        }
        for (var i = 0; i < ClosedCards + OpenCards; i++)
        {
            // Oldest first, so each card is raised and closed at its own moment, the newest of them a few minutes before Now.
            clock.Set(Now.AddMinutes(-11 * (ClosedCards + OpenCards - i)));
            var card = state.RaiseCard(CardBin.ForYou, "landed", $"flight/C{i}", $"C{i} landed", detail: new string('d', 400));
            if (i < ClosedCards)
            {
                state.CloseCard(card.Id, "seen", "tests");
            }
        }
        clock.Set(Now);
        return state;
    }

    private static long Size(SnapshotEvent snapshot) => JsonSerializer.SerializeToUtf8Bytes<NodeEvent>(snapshot, PilotJsonContext.Default.NodeEvent).Length;

    [Fact]
    public void TheBytesOfEachPartOfTodaysClientSnapshotAreReportedSoTheRuleAimsAtWhatIsBig()
    {
        var state = BuildSe1State();
        var sink = new MirrorSink();
        using var subscription = state.Subscribe(since: null, stream: null, sink);
        var snapshot = sink.Events.OfType<SnapshotEvent>().Single();
        var total = Size(snapshot);

        var parts = new (string Name, long Bytes)[]
        {
            ("sessions", total - Size(snapshot with { Sessions = [] })),
            ("cards", total - Size(snapshot with { Cards = [] })),
            ("jobs", total - Size(snapshot with { Jobs = [] })),
            ("flights", total - Size(snapshot with { Flights = [] })),
            ("legs", total - Size(snapshot with { Legs = [] })),
        };
        var rest = total - parts.Sum(p => p.Bytes);
        output.WriteLine($"today's client snapshot: {total} bytes; " + string.Join(", ", parts.Select(p => $"{p.Name} {p.Bytes}")) + $", the rest {rest}");
        output.WriteLine($"{snapshot.Sessions.Length} sessions, {snapshot.Flights.Length} flights, {snapshot.Cards.Length} cards, {snapshot.Jobs.Length} jobs");

        parts.Max(p => p.Bytes).ShouldBe(parts.First(p => p.Name == "sessions").Bytes, "the ended sessions are the biggest part");
    }

    [Fact]
    public void TheInPlaySnapshotOfAnSe1SizedStateIsUnderOneMegabyteAndTheDefaultOneIsUnchanged()
    {
        var log = new List<string>();
        var state = BuildSe1State(log);

        var whole = new MirrorSink();
        using var wholeSubscription = state.Subscribe(since: null, stream: null, whole);
        var wholeSnapshot = whole.Events.OfType<SnapshotEvent>().Single();
        wholeSnapshot.Sessions.Length.ShouldBe(Sessions, "the default scope sends every session, as an older client expects");
        wholeSnapshot.Flights.Length.ShouldBe(Flights);

        var play = new MirrorSink();
        using var playSubscription = state.Subscribe(since: null, stream: null, play, SnapshotScopes.InPlay, ClientKinds.Gui);
        var snapshot = play.Events.OfType<SnapshotEvent>().Single();
        var bytes = Size(snapshot);
        output.WriteLine($"in-play snapshot {bytes} bytes (whole {Size(wholeSnapshot)}): {snapshot.Sessions.Length} sessions, {snapshot.Cards.Length} cards, {snapshot.Jobs.Length} jobs");

        bytes.ShouldBeLessThan(1_000_000);
        snapshot.Seq.ShouldBe(wholeSnapshot.Seq);
        snapshot.Flights.Length.ShouldBe(wholeSnapshot.Flights.Length, "every flight the node holds is in play");
        snapshot.Legs.Length.ShouldBe(wholeSnapshot.Legs.Length);
        log.Count.ShouldBe(2);
        log[0].ShouldContain("client unknown, scope full");
        log[1].ShouldContain("client gui, scope inplay");
    }

    /// <summary>#1894: the window's Planned choice lists flights at the gate and queued jobs, so the in-play snapshot carries every flight that is not landed and every queued job.</summary>
    [Fact]
    public void EveryFlightNotLandedAndEveryQueuedJobIsInTheInPlaySnapshotSoPlannedShowsThemAtOnce()
    {
        var state = BuildSe1State();
        var sink = new MirrorSink();
        using var subscription = state.Subscribe(since: null, stream: null, sink, SnapshotScopes.InPlay, ClientKinds.Gui);
        var snapshot = sink.Events.OfType<SnapshotEvent>().Single();
        var all = state.Snapshot();

        var codes = snapshot.Flights.Select(f => f.Code).ToHashSet();
        var unlanded = all.Flights.Where(f => f.State != FlightState.Landed).ToArray();
        unlanded.ShouldNotBeEmpty();
        unlanded.ShouldAllBe(f => codes.Contains(f.Code));
        var legs = snapshot.Legs.Select(l => l.Flight + "/" + l.Name).ToHashSet();
        all.Legs.Where(l => unlanded.Any(f => f.Code == l.Flight)).ShouldAllBe(l => legs.Contains(l.Flight + "/" + l.Name));
        var queued = all.Jobs.Where(j => j.State == JobState.Queued).ToArray();
        var jobIds = snapshot.Jobs.Select(j => j.Id).ToHashSet();
        queued.ShouldAllBe(j => jobIds.Contains(j.Id));
    }

    [Fact]
    public void EveryRowTheGuisInPlayKeepsIsInTheInPlaySnapshot()
    {
        var state = BuildSe1State();
        var sink = new MirrorSink();
        using var subscription = state.Subscribe(since: null, stream: null, sink, SnapshotScopes.InPlay, ClientKinds.Tui);
        var snapshot = sink.Events.OfType<SnapshotEvent>().Single();

        var sessionIds = snapshot.Sessions.Select(s => s.Id).ToHashSet();
        var all = state.Snapshot();
        // SessionsView.InPlay: working, waiting and idle.
        all.Sessions.Where(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle).ShouldAllBe(s => sessionIds.Contains(s.Id));
        // The Flights page reads the ended workers of a flight still flying (tokens, review cost).
        all.Sessions.Where(s => s.Flight is { } f && int.Parse(f[3..]) < FlyingFlights).ShouldAllBe(s => sessionIds.Contains(s.Id));
        // And the ones that ended within the window.
        all.Sessions.Where(s => s.EndedAt >= Now - InPlayWindows.SessionsEnded).ShouldAllBe(s => sessionIds.Contains(s.Id));
        // A landed flight's old ended session is history.
        sessionIds.ShouldNotContain($"s{Sessions - 1:00000}");

        // CardsView: every open card, and the closed ones of the window.
        var cardIds = snapshot.Cards.Select(c => c.Id).ToHashSet();
        all.Cards.Where(c => c.State == CardState.Open).ShouldAllBe(c => cardIds.Contains(c.Id));
        all.Cards.Where(c => c.State == CardState.Closed && c.ClosedAt >= Now - InPlayWindows.CardsClosed).ShouldAllBe(c => cardIds.Contains(c.Id));
        snapshot.Cards.Length.ShouldBeLessThan(all.Cards.Length);

        // JobsView.InPlay: running and queued, and what finished in the last JobsFinished.
        var jobIds = snapshot.Jobs.Select(j => j.Id).ToHashSet();
        all.Jobs.Where(j => j.State is JobState.Queued or JobState.Running).ShouldAllBe(j => jobIds.Contains(j.Id));
        all.Jobs.Where(j => j.EndedAt >= Now - InPlayWindows.JobsFinished).ShouldAllBe(j => jobIds.Contains(j.Id));
        snapshot.Jobs.Length.ShouldBeLessThan(all.Jobs.Length);
    }
}
