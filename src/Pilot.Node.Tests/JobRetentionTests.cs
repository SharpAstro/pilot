using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2038: ended jobs older than forget-ended-after leave the live state through journaled events, are kept on disk beside their logs, and their ids never
/// come back. In memory against a fake clock: no process, no wall-clock wait. The scale test keeps the dropped rows in memory (the disk store is proved by the small tests here and by StateBoundTests (Slow), which is the production-scale run); the tests that read a row back use the kept rows in a temp folder the test removes.
/// </summary>
public sealed class JobRetentionTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(3);
    private const int JobCount = 10_000;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2jr-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Keeps every event in order, as a journal does, so the test can replay them and feed a mirror.
    private sealed class MemoryJournal : INodeJournal
    {
        public List<NodeEvent> Deltas { get; } = [];

        public SnapshotEvent? Snapshot { get; set; }

        public NodeHistory Load() => new("stream", Snapshot, [.. Deltas]);

        public void Append(NodeEvent nodeEvent, ReadOnlyMemory<byte> json)
        {
            if (nodeEvent is not SnapshotEvent)
            {
                Deltas.Add(nodeEvent);
            }
        }
    }

    private static string IdOf(int n) => $"j{n}";

    private JobRow Job(int n, JobState state, DateTimeOffset started, string? flight = null) => new()
    {
        Id = IdOf(n), Command = "dotnet test", Cwd = "/r", State = state, Timeout = TimeSpan.FromMinutes(10), StartedAt = started,
        EndedAt = state is JobState.Queued or JobState.Running ? null : started.AddMinutes(1), LogPath = Path.Combine(_root, "jobs", $"j{n}.log"), Flight = flight,
    };

    private static FlightRow Flight(string code) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r", Issue = 1, Title = "t", Branch = "flight/x", Worktree = "/w", Base = "main", State = FlightState.Flying,
        CreatedAt = Start, PullRequest = null, ReviewRounds = [],
    };

    private NodeState Open(INodeJournal journal, DateTimeOffset now, IJobRecords? records = null) => new(journal, new FakeTime(now)) { JobRecords = records ?? new JobRecords(_root) };

    // 10,000 jobs, one every 8.64 minutes over 60 days: every 500th still running, every 777th of a flight that is in the state, j9000 named by a leg.
    private static (JobRow[] Jobs, DateTimeOffset Now) Make(Func<int, JobState, DateTimeOffset, string?, JobRow> job)
    {
        var step = TimeSpan.FromDays(60) / JobCount;
        var rows = new JobRow[JobCount];
        for (var i = 1; i <= JobCount; i++)
        {
            var state = i % 500 == 0 ? JobState.Running : i % 7 == 0 ? JobState.Failed : JobState.Succeeded;
            rows[i - 1] = job(i, state, Start + (step * i), i % 777 == 0 ? "KEEP1" : null);
        }
        return (rows, Start + TimeSpan.FromDays(60) + TimeSpan.FromHours(1));
    }

    private static bool ShouldStay(JobRow j, DateTimeOffset now) =>
        j.State is JobState.Queued or JobState.Running || (j.EndedAt ?? j.StartedAt) > now - Window || j.Flight == "KEEP1" || j.Id == "j9000";

    [Fact]
    public async Task AfterTheSweepsTheStateHoldsOnlyRunningRecentOrFlightJobsAndNoIdComesBackAfterAReplayOrASnapshotReload()
    {
        var journal = new MemoryJournal();
        var (rows, now) = Make(Job);
        var records = new MemoryJobRecords();
        var state = Open(journal, now, records);
        var mirror = new NodeMirror();
        mirror.Apply(state.Snapshot());
        state.PutFlight(Flight("KEEP1"));
        state.PutLeg(new LegRow { Flight = "KEEP1", Name = "only", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, WorkerJob = "j9000" });
        foreach (var row in rows)
        {
            state.PutJob(row);
        }
        var fed = journal.Deltas.Count;
        foreach (var delta in journal.Deltas)
        {
            mirror.Apply(delta);
        }
        mirror.Jobs.Count.ShouldBe(JobCount);

        var sweep = new JobRetentionSweep(state, new FakeTime(now)) { Pause = TimeSpan.Zero, After = () => Window };
        var removed = await sweep.SweepAsync(Ct);
        // A second sweep finds nothing more.
        (await sweep.SweepAsync(Ct)).ShouldBe(0);

        var expected = rows.Where(j => ShouldStay(j, now)).Select(j => j.Id).Order().ToArray();
        removed.ShouldBe(JobCount - expected.Length);
        state.Jobs().Select(j => j.Id).Order().ToArray().ShouldBe(expected);
        state.Jobs().All(j => ShouldStay(j, now)).ShouldBeTrue();

        // Thousands of jobs went in batches, never one event per job.
        var events = journal.Deltas.Skip(fed).OfType<JobsRemovedEvent>().ToList();
        events.Count.ShouldBe((int)Math.Ceiling(removed / 300.0));
        events.ShouldAllBe(e => e.Ids.Length <= 300);
        // Every id a removal event names is in the store by the end; that each was saved before its event is the Save-then-drop order in the code, proved with the disk store by the small tests.
        events.SelectMany(e => e.Ids).ShouldAllBe(id => records.Has(id));

        // The mirror drops them as the node does.
        foreach (var delta in journal.Deltas.Skip(fed))
        {
            mirror.Apply(delta);
        }
        mirror.Jobs.Keys.Order().ToArray().ShouldBe(expected);

        // Ids never come back: after the drop, after a journal replay and after a snapshot reload.
        var snapshot = state.Snapshot();
        state.NextJobId().ShouldBe($"j{JobCount + 1}");
        var replayed = Open(journal, now, records);
        replayed.Jobs().Select(j => j.Id).Order().ToArray().ShouldBe(expected);
        replayed.NextJobId().ShouldBe($"j{JobCount + 1}");
        var fromSnapshot = Open(new MemoryJournal { Snapshot = snapshot }, now, records);
        fromSnapshot.Jobs().Select(j => j.Id).Order().ToArray().ShouldBe(expected);
        fromSnapshot.NextJobId().ShouldBe($"j{JobCount + 1}");

        // Even with the highest row dropped and no snapshot field, the removal event's number holds the count.
        var lastEvent = events[^1];
        lastEvent.HighestJobNumber.ShouldBe(JobCount);
    }

    [Fact]
    public async Task AJobTheSweepTookOutIsReadFromDiskWithItsLogPath()
    {
        var journal = new MemoryJournal();
        var now = Start + TimeSpan.FromDays(30);
        var state = Open(journal, now);
        var old = Job(1, JobState.Failed, Start);
        Directory.CreateDirectory(Path.Combine(_root, "jobs"));
        File.WriteAllText(old.LogPath, "line one\nline two\n");
        state.PutJob(old);
        state.PutJob(Job(2, JobState.Succeeded, now - TimeSpan.FromHours(1)));

        (await new JobRetentionSweep(state, new FakeTime(now)) { Pause = TimeSpan.Zero, After = () => Window }.SweepAsync(Ct)).ShouldBe(1);

        state.Jobs().Select(j => j.Id).ShouldBe(["j2"]);
        var kept = state.FindJob("j1").ShouldNotBeNull();
        kept.State.ShouldBe(JobState.Failed);
        kept.Command.ShouldBe("dotnet test");
        JobLogs.Tail(kept.LogPath).ShouldNotBeNull().Lines.ShouldBe(["line one", "line two"]);
        state.FindJob("j2").ShouldNotBeNull();
        state.FindJob("j99").ShouldBeNull();
        state.FindJob("../j1").ShouldBeNull();
        File.Exists(Path.Combine(_root, "jobs", "j1.row.json")).ShouldBeTrue();
    }

    [Fact]
    public async Task OffKeepsEveryJobAndAQueuedOrRunningOneIsNeverTaken()
    {
        var journal = new MemoryJournal();
        var now = Start + TimeSpan.FromDays(90);
        var state = Open(journal, now);
        state.PutJob(Job(1, JobState.Succeeded, Start));
        state.PutJob(Job(2, JobState.Running, Start));
        state.PutJob(Job(3, JobState.Queued, Start));

        (await new JobRetentionSweep(state, new FakeTime(now)) { Pause = TimeSpan.Zero, After = () => null }.SweepAsync(Ct)).ShouldBe(0);
        state.Jobs().Length.ShouldBe(3);

        (await new JobRetentionSweep(state, new FakeTime(now)) { Pause = TimeSpan.Zero, After = () => Window }.SweepAsync(Ct)).ShouldBe(1);
        state.Jobs().Select(j => j.Id).Order().ToArray().ShouldBe(["j2", "j3"]);
        state.RemoveJobs(["j2", "j3"]).ShouldBe(0);
    }

    [Fact]
    public void TheSettingReadsAsThreeDaysTakesDaysAndOffAndRefusesOutOfBounds()
    {
        new RoleModels(new NodeSettings()).ForgetEndedAfter.ShouldBe(TimeSpan.FromDays(3));
        var days = NodeSettings.With(new NodeSettings(), "forget-ended-after", ["7d"]).Settings.ShouldNotBeNull();
        new RoleModels(days).ForgetEndedAfter.ShouldBe(TimeSpan.FromDays(7));
        var off = NodeSettings.With(days, "forget-ended-after", ["off"]).Settings.ShouldNotBeNull();
        new RoleModels(off).ForgetEndedAfter.ShouldBeNull();
        NodeSettings.With(days, "forget-ended-after", ["default"]).Settings.ShouldNotBeNull().ForgetEndedAfter.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), "forget-ended-after", ["1m"]).Error.ShouldNotBeNull();
    }
}
