using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The readers of the node's stream other than the GUI and TUI (PIL1723): each opens with its client kind and the in-play scope, and asks the
/// history only for what shows ended rows. Counted from the node's own log line per snapshot it builds, against an in-memory node.
/// </summary>
public sealed class SnapshotReadersTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Old = DateTimeOffset.UtcNow.AddDays(-3);

    private static SessionRow Session(string id, SessionState state, DateTimeOffset? ended = null) => new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "session " + id, Kind = SessionKind.Background, Cwd = "/work/" + id,
        Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0,
        StartedAt = DateTimeOffset.UtcNow.AddDays(-4), EndedAt = ended, Gone = ended is not null,
    };

    private static JobRow Job(string id, JobState state, DateTimeOffset started, DateTimeOffset? ended = null) => new JobRow
    {
        Id = id, Command = "dotnet test", Cwd = "/repo", State = state, LogPath = "/logs/" + id + ".log", Timeout = TimeSpan.FromMinutes(30), StartedAt = started, EndedAt = ended,
    };

    /// <summary>A node holding a live session and job and, older than any in-play window, an ended session and a finished job; its snapshot log lines are kept.</summary>
    private static async Task<(NodeHarness Node, List<string> Log)> StartAsync(INodeJournal? journal = null, int? olderWire = null, FakeJobLauncher? jobLauncher = null)
    {
        var node = await NodeHarness.StartAsync(Ct, journal: journal, jobLauncher: jobLauncher, olderWire: olderWire);
        var log = new List<string>();
        node.State.StageLog = line =>
        {
            lock (log)
            {
                log.Add(line);
            }
        };
        node.State.PutSession(Session("live0001", SessionState.Idle));
        node.State.PutSession(Session("old00001", SessionState.Ended, Old));
        node.State.PutJob(Job("j-run", JobState.Running, DateTimeOffset.UtcNow.AddMinutes(-1)));
        node.State.PutJob(Job("j-old", JobState.Succeeded, Old.AddMinutes(-5), Old));
        return (node, log);
    }

    private static string[] Snapshots(List<string> log)
    {
        lock (log)
        {
            return [.. log.Where(l => l.StartsWith("client snapshot built", StringComparison.Ordinal))];
        }
    }

    private static async Task<(int Exit, string Output)> Pilot(NodeHarness node, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", node.SocketPath, .. args], Path.GetTempPath(), output, error, Ct);
        return (exit, output.ToString() + error);
    }

    [Fact]
    public async Task AJobListOpensOnceAsTheCliInPlayAndStillShowsTheFinishedJobsFromHistory()
    {
        var (node, log) = await StartAsync();
        await using var _ = node;

        var (exit, output) = await Pilot(node, "jobs");

        exit.ShouldBe(0, output);
        output.ShouldContain("j-run");
        output.ShouldContain("j-old");
        var snapshots = Snapshots(log);
        snapshots.Length.ShouldBe(1);
        snapshots[0].ShouldContain("client cli");
        snapshots[0].ShouldContain("scope inplay");
        // Only the running job came in the snapshot; the finished one came by the history ask on the same stream.
        snapshots[0].ShouldContain(" 1 jobs");
    }

    [Fact]
    public async Task CardsOpensOnceInPlayAndCardsAllStillAsksTheHistoryOnTheSameStream()
    {
        var (node, log) = await StartAsync();
        await using var _ = node;
        var card = node.State.RaiseCard(CardBin.ForYou, "landed", "flight/C1", "C1 landed");

        (await Pilot(node, "cards")).Output.ShouldContain(card.Id);
        (await Pilot(node, "cards", "--all")).Output.ShouldContain(card.Id);

        var snapshots = Snapshots(log);
        snapshots.Length.ShouldBe(2);
        snapshots.ShouldAllBe(s => s.Contains("client cli") && s.Contains("scope inplay"));
    }

    private static string[] Histories(List<string> log)
    {
        lock (log)
        {
            return [.. log.Where(l => l.StartsWith("client history sent", StringComparison.Ordinal))];
        }
    }

    [Fact]
    public async Task AStatusOfALandedFlightAsksTheHistoryOnceOnItsOneConnect()
    {
        // A card closed three days ago, made on a node whose clock stood there: the node under test restores it from its journal.
        var journal = new InMemoryJournal();
        var seed = new NodeState(journal, new InPlaySnapshotTests.Clock(Old));
        var card = seed.RaiseCard(CardBin.Handled, "landed", "flight/PIL9", "PIL9 old landing card");
        seed.CloseCard(card.Id, "seen", "tests");
        var (node, log) = await StartAsync(journal);
        await using var _ = node;
        node.State.PutFlight(new FlightRow
        {
            Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/w", Base = "main", State = FlightState.Landed, CreatedAt = Old.AddDays(-1),
        });
        node.State.PutSession(Session("pil9wrk1", SessionState.Ended, Old) with { Flight = "PIL9", Name = "se1-pil9-oldworker" });
        var (exit, output) = await Pilot(node, "status", "PIL9");

        exit.ShouldBe(0, output);
        // A flight's status page names the flight and its plane, not its sessions; what it asks the history for is the ended rows of a landed flight.
        output.ShouldContain("PIL9");
        output.ShouldContain("landed");
        Snapshots(log).Length.ShouldBe(1);
        Histories(log).Length.ShouldBe(1);
    }

    [Fact]
    public async Task AStatusOfAFlightInTheAirAsksNoHistory()
    {
        var (node, log) = await StartAsync();
        await using var _ = node;
        node.State.PutFlight(new FlightRow
        {
            Code = "PIL8", Repo = "pilot", RepoPath = "/r", Issue = 8, Branch = "flight/pil8", Worktree = "/r/w8", Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
        });

        var (exit, output) = await Pilot(node, "status", "PIL8");

        exit.ShouldBe(0, output);
        Snapshots(log).Length.ShouldBe(1);
        Histories(log).ShouldBeEmpty();
    }

    [Fact]
    public async Task AJobOfFinishedWorkAsksHistoryAndARunningJobDoesNot()
    {
        var (node, log) = await StartAsync();
        await using var _ = node;

        var running = await Pilot(node, "job", "j-run");
        running.Exit.ShouldBe(0, running.Output);
        Snapshots(log).Length.ShouldBe(1);
        Histories(log).ShouldBeEmpty();

        var finished = await Pilot(node, "job", "j-old");
        finished.Exit.ShouldBe(0, finished.Output);
        finished.Output.ShouldContain("j-old");
        Snapshots(log).Length.ShouldBe(2);
        Histories(log).Length.ShouldBe(1);
    }

    [Fact]
    public async Task RunConnectsOnceAndAsksNoHistory()
    {
        // The job runs on the in-memory launcher (#933): `echo hi` prints its line and ends with 0, and no real shell starts.
        var launcher = new FakeJobLauncher(TimeProvider.System);
        var (node, log) = await StartAsync(jobLauncher: launcher);
        await using var _ = node;

        var (exit, output) = await Pilot(node, "run", "--", "echo", "hi");

        exit.ShouldBe(0, output);
        output.ShouldContain("job ");
        // Counted before the test's own watch below subscribes, which builds a snapshot of its own.
        var snapshots = Snapshots(log);
        var histories = Histories(log);
        snapshots.Length.ShouldBe(1, "before this leg a run connected once per look at its job, up to 22 times");
        snapshots[0].ShouldContain("client cli");
        histories.ShouldBeEmpty();
        // The run's job is the only one not seeded; waited for as the state changes (no timer) until the fake ended it. The wait looks
        // at the state before it waits, so a job that ended before the watch subscribed is seen.
        var (changes, subscription) = StateChanges.Watch(node.State);
        using var __ = subscription;
        await changes.UntilAsync(() => node.State.Jobs().Any(j => j.Id is not ("j-run" or "j-old") && j.EndedAt is not null), TimeSpan.FromSeconds(25), Ct, "the run's job did not end");
        launcher.Starts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ASnapshotReadWithHistoryHoldsTheEndedRowsAndOneWithoutLeavesThemOut()
    {
        var (node, log) = await StartAsync();
        await using var _ = node;

        var inPlay = await PilotCommand.SnapshotAsync(node.Client, Ct, kind: ClientKinds.Mcp);
        var whole = await PilotCommand.SnapshotAsync(node.Client, Ct, history: true, kind: ClientKinds.Mcp);

        inPlay.Sessions.Select(s => s.Id).ShouldBe(["live0001"]);
        inPlay.Jobs.Select(j => j.Id).ShouldBe(["j-run"]);
        whole.Sessions.Select(s => s.Id).Order().ShouldBe(["live0001", "old00001"]);
        whole.Jobs.Select(j => j.Id).Order().ShouldBe(["j-old", "j-run"]);
        Snapshots(log).ShouldAllBe(s => s.Contains("client mcp") && s.Contains("scope inplay"));
        Snapshots(log).Length.ShouldBe(2);
    }

    [Fact]
    public async Task ASessionWaitOnAnOldEndedSessionFindsItInTheHistoryOnOneConnect()
    {
        var (node, log) = await StartAsync();
        await using var _ = node;
        var output = new StringWriter();
        var error = new StringWriter();

        var exit = await SessionWait.RunAsync(node.Client, "old00001", until: null, TimeSpan.FromSeconds(20), output, error, Ct);

        exit.ShouldBe(0, output.ToString() + error);
        output.ToString().ShouldContain("old00001");
        var snapshots = Snapshots(log);
        snapshots.Length.ShouldBe(1);
        snapshots[0].ShouldContain("client cli");
        snapshots[0].ShouldContain("scope inplay");
    }

    [Fact]
    public async Task ASessionWaitOnALiveSessionNeverAsksTheHistory()
    {
        var (node, log) = await StartAsync();
        await using var _ = node;
        var output = new StringWriter();
        var error = new StringWriter();

        var exit = await SessionWait.RunAsync(node.Client, "live0001", until: null,TimeSpan.FromSeconds(20), output, error, Ct);

        exit.ShouldBe(0, output.ToString() + error);
        Snapshots(log).Length.ShouldBe(1);
    }

    [Fact]
    public async Task AStreamOpenedWithNoScopeIsWholeAsBefore()
    {
        // A client that names no scope (one built before wire 35) gets the whole snapshot from a current node, as it always did.
        var (node, _) = await StartAsync();
        await using var _ = node;
        await using var events = await node.Client.OpenEventsAsync(since: null, stream: null, Ct);
        var whole = (await events.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>();

        whole.Sessions.Select(s => s.Id).Order().ShouldBe(["live0001", "old00001"]);
    }

    [Fact]
    public async Task AReaderOfAnOlderNodeAsksNoHistoryAndShowsTheEndedRowsFromItsWholeSnapshot()
    {
        // A node that says wire 34 reads no scope and sends the whole snapshot: SnapshotAsync's older-node branch takes it as it is and asks nothing.
        var journal = new InMemoryJournal();
        var seed = new NodeState(journal, new InPlaySnapshotTests.Clock(Old));
        var card = seed.RaiseCard(CardBin.Handled, "landed", "flight/PIL9", "PIL9 old landing card");
        seed.CloseCard(card.Id, "seen", "tests");
        var (node, log) = await StartAsync(journal, olderWire: 34);
        await using var _ = node;
        (await node.Client.GetNodeAsync(Ct)).WireVersion.ShouldBe(34);

        var (jobsExit, jobs) = await Pilot(node, "jobs");
        var (cardsExit, cards) = await Pilot(node, "cards", "--all");
        var snapshot = await PilotCommand.SnapshotAsync(node.Client, Ct, history: true, kind: ClientKinds.Mcp);

        jobsExit.ShouldBe(0, jobs);
        jobs.ShouldContain("j-run");
        jobs.ShouldContain("j-old");
        cardsExit.ShouldBe(0, cards);
        cards.ShouldContain(card.Id);
        snapshot.Sessions.Select(s => s.Id).Order().ShouldBe(["live0001", "old00001"]);
        Histories(log).ShouldBeEmpty();
        var snapshots = Snapshots(log);
        snapshots.Length.ShouldBe(3);
        snapshots.ShouldAllBe(s => s.Contains("scope full"));
    }
}
