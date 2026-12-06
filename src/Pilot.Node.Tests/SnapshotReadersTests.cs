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
    private static async Task<(NodeHarness Node, List<string> Log)> StartAsync()
    {
        var node = await NodeHarness.StartAsync(Ct);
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

    [Fact]
    public async Task AStatusOfALandedFlightAndAJobShowReadEndedRowsAndTakeOneConnectEach()
    {
        var (node, log) = await StartAsync();
        await using var _ = node;
        node.State.PutFlight(new FlightRow
        {
            Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/w", Base = "main", State = FlightState.Landed, CreatedAt = Old,
        });

        (await Pilot(node, "status", "PIL9")).Exit.ShouldBe(0);
        var (exit, output) = await Pilot(node, "job", "j-old");

        exit.ShouldBe(0, output);
        output.ShouldContain("j-old");
        Snapshots(log).Length.ShouldBe(2);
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
    public async Task AReaderOfAnOlderNodeIsReadAsBeforeBecauseItsSnapshotIsWhole()
    {
        // A node below wire 35 ignores the scope and sends the whole snapshot: the default scope is that stream, and a command reads it unchanged.
        var (node, _) = await StartAsync();
        await using var _ = node;
        await using var events = await node.Client.OpenEventsAsync(since: null, stream: null, Ct);
        var whole = (await events.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>();

        whole.Sessions.Select(s => s.Id).Order().ShouldBe(["live0001", "old00001"]);
    }
}
