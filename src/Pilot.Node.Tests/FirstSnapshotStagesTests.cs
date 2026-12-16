using System.Diagnostics;
using System.Text.Json;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The stages of a client's first snapshot on a store the size of SE1's (pilot #1716: 3,423 sessions, 117 flights, its jobs and its cards, most of
/// them older than the 7 days a client keeps): the build under the node's lock, the serialise, and the read-back a window does. Each stage's
/// time is written to the test output, so a run says where the time goes. Before the fix the build copied every card and job there ever was and then
/// filtered the copy; now only the rows a client shows are copied.
/// </summary>
public sealed class FirstSnapshotStagesTests(Xunit.ITestOutputHelper output)
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => start;
    }

    private sealed class Sink : INodeEventSink
    {
        public SnapshotEvent? Snapshot { get; private set; }
        public int Capacity => 1000;
        public bool TryWrite(byte[] message) => true;
        public bool TryWriteSnapshot(SnapshotEvent snapshot) { Snapshot = snapshot; return true; }
        public void Overflowed() { }
    }

    private const int Sessions = 3423;
    private const int Flights = 117;
    private const int ClosedCards = 4000;
    private const int OpenCards = 40;
    private const int Jobs = 6000;

    [Fact]
    public void TheFirstSnapshotOfAnSe1SizedStoreBuildsWithoutCopyingTheHistoryAndEachStageIsTimed()
    {
        var now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var lines = new List<string>();
        var state = new NodeState(new InMemoryJournal(), new Clock(now)) { StageLog = lines.Add };
        for (var i = 0; i < Sessions; i++)
        {
            state.PutSession(new SessionRow
            {
                Id = $"s{i:00000}", SessionId = $"s{i:00000}-0000-4000-8000-000000000000", Name = $"se1-pil{i}-worker", Kind = SessionKind.Background, Cwd = "/work/x",
                Role = SessionRole.Worker, Flight = $"PIL{i % Flights}", ContextTokens = 1_000, ContextWindow = 200_000, State = SessionState.Idle, Gone = true,
                SpendWeighted = 0, StartedAt = now.AddHours(-i),
            });
        }
        for (var i = 0; i < Flights; i++)
        {
            state.PutFlight(new FlightRow { Code = $"PIL{i}", Repo = "pilot", RepoPath = "/r", Issue = i + 1, Branch = $"flight/pil{i}", Worktree = "/r/w", Base = "main", State = FlightState.Flying, CreatedAt = now });
        }
        for (var i = 0; i < Jobs; i++)
        {
            var ended = now.AddDays(-30).AddMinutes(i);
            state.PutJob(new JobRow { Id = $"j{i:00000}", Command = "dotnet test", Cwd = "/repo", State = JobState.Succeeded, LogPath = $"/logs/{i}.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = ended, EndedAt = ended });
        }
        for (var i = 0; i < ClosedCards + OpenCards; i++)
        {
            var card = state.RaiseCard(CardBin.ForYou, "landed", $"flight/C{i}", $"C{i} landed", detail: new string('d', 400));
            if (i < ClosedCards)
            {
                state.CloseCard(card.Id, "seen", "tests");
            }
        }

        var sink = new Sink();
        var build = Stopwatch.StartNew();
        using var subscription = state.Subscribe(since: null, stream: null, sink);
        var buildMs = build.Elapsed.TotalMilliseconds;
        var snapshot = sink.Snapshot.ShouldNotBeNull();

        var serialise = Stopwatch.StartNew();
        var bytes = JsonSerializer.SerializeToUtf8Bytes<NodeEvent>(snapshot, PilotJsonContext.Default.NodeEvent);
        var serialiseMs = serialise.Elapsed.TotalMilliseconds;

        var read = Stopwatch.StartNew();
        var back = JsonSerializer.Deserialize(bytes, PilotJsonContext.Default.NodeEvent).ShouldBeOfType<SnapshotEvent>();
        var readMs = read.Elapsed.TotalMilliseconds;

        var mirror = new NodeMirror();
        var apply = Stopwatch.StartNew();
        mirror.Apply(back);
        var applyMs = apply.Elapsed.TotalMilliseconds;

        output.WriteLine($"build {buildMs:0.#} ms, serialise {serialiseMs:0.#} ms ({bytes.Length} bytes), deserialise {readMs:0.#} ms, mirror apply {applyMs:0.#} ms");
        output.WriteLine($"{snapshot.Sessions.ShouldNotBeNull().Length} sessions, {snapshot.Flights.ShouldNotBeNull().Length} flights, {snapshot.Cards.ShouldNotBeNull().Length} cards, {snapshot.Jobs.ShouldNotBeNull().Length} jobs");

        snapshot.Sessions.ShouldNotBeNull().Length.ShouldBe(Sessions);
        snapshot.Flights.ShouldNotBeNull().Length.ShouldBe(Flights);
        snapshot.Jobs.ShouldNotBeNull().Length.ShouldBe(0, "every job ended 30 days ago, past a client's history");
        var line = lines.ShouldHaveSingleItem();
        line.ShouldContain("client snapshot built in");
        line.ShouldContain("client unknown, scope full");
    }
}
