using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// A session the node left stopped mid-resume (a say stopped it, then the node died or gave up before the resume) is the node's own
/// interruption, not an end: the next node tells the end of its running job to it, which resumes it (PIL1543).
/// </summary>
public sealed class LeftStoppedResumeTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Worker = "b2c3d4e5";

    private readonly TempProfile _profile = new TempProfile();
    private readonly string _root = Directory.CreateTempSubdirectory("left-stopped-").FullName;
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly StringWriter _log = new();

    public void Dispose()
    {
        _profile.Dispose();
        TestDirs.DeleteTree(_root);
    }

    private string Cwd => _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    private string LedgerFile => SessionLedger.FileIn(Path.Combine(_root, "data"));

    private SessionLedger NewLedger()
    {
        var ledger = new SessionLedger(LedgerFile);
        if (ledger.Find([Worker]) is null)
        {
            ledger.Started(Worker, "pil5-worker", SessionRoles.Resolve("pil5-worker", background: true), SessionStartReasons.Other, "claude-sonnet-5-5");
        }
        return ledger;
    }

    private static CommandRequest Say(string text) => new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(Worker), Args = [text], Who = "tests" };

    /// <summary>A node on the ledger file: its first node has the worker idle and a say in the middle of stopping it, never released.</summary>
    private async Task<TaskCompletionSource> FirstNodeCutMidStopAsync()
    {
        var ledger = NewLedger();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var tracker = new SessionTracker(state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance) { Launched = ledger };
        var delivery = new FakeSessionDelivery(_agents);
        var messenger = new SessionMessenger(state, tracker, delivery, TextWriter.Null, ledger: ledger);
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-worker", "done", pid: 4343, status: "idle", cwd: Cwd));
        await tracker.PollAsync(Ct);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        delivery.DuringStop = async () =>
        {
            entered.SetResult();
            await release.Task;
        };
        _ = messenger.SayAsync(Say("the marker"), Ct);
        await entered.Task.WaitAsync(Ct);
        return release;
    }

    private sealed record Restarted(NodeState State, JobRunner Jobs, FakeSessionDelivery Delivery, SessionLedger Ledger);

    /// <summary>The next node: same ledger file, the worker listed stopped with no process, owning a job that has ended.</summary>
    private async Task<Restarted> RestartAsync()
    {
        var ledger = NewLedger();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var tracker = new SessionTracker(state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance)
        {
            Launched = ledger,
            JobRecord = _ => new ClaudeJobRecord("stopped", null),
        };
        var delivery = new FakeSessionDelivery(_agents);
        var messenger = new SessionMessenger(state, tracker, delivery, TextWriter.Null, ledger: ledger);
        var jobs = new JobRunner(state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            Ledger = ledger,
            Log = _log,
            Say = (command, token) => messenger.SayAsync(command, token),
            EndedForGood = tracker.IsEndedForGood,
            EndedAfterTurn = tracker.EndedAfterFinishedTurn,
        };
        var dropped = new List<string>();
        tracker.DropJobs = (owners, why) => dropped.Add(why);
        _dropped = dropped;
        // A row only exists once it has been listed live (a restarted node restores it from its journal), so it is seen live first,
        // with a transcript on disk as the tracker reads one.
        if (!File.Exists(_profile.TranscriptPath(AgentRows.SessionB)))
        {
            _profile.Append(_profile.TranscriptPath(AgentRows.SessionB), Lines.Assistant("m1", input: 1));
        }
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-worker", "working", pid: 4343, status: "busy", cwd: Cwd));
        await tracker.PollAsync(Ct);
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-worker", "stopped", cwd: Cwd));
        await tracker.PollAsync(Ct);
        await tracker.PollAsync(Ct);
        await tracker.PollAsync(Ct);
        state.Sessions().Single(s => s.Id == Worker).State.ShouldBe(SessionState.Ended);
        return new Restarted(state, jobs, delivery, ledger);
    }

    private List<string> _dropped = [];

    private static async Task TellEndAsync(Restarted node)
    {
        var job = new JobRow
        {
            Id = "j10903", Command = "echo hi", Cwd = Path.GetTempPath(), Owner = Worker, State = JobState.Failed, ExitCode = 1,
            LogPath = Path.Combine(Path.GetTempPath(), "j10903.log"), Timeout = TimeSpan.FromMinutes(1),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2), EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        node.State.PutJob(job);
        await node.Jobs.TellAsync(job, Ct);
    }

    [Fact]
    public async Task ASayCutByTheNodesStopLeavesTheSessionResumableAndItsJobsEndIsToldToIt()
    {
        var release = await FirstNodeCutMidStopAsync();
        try
        {
            NewLedger().Find([Worker])!.ResumeMark.ShouldNotBeNull().Text.ShouldBe("the marker");

            var node = await RestartAsync();
            node.Ledger.LeftMidResume([Worker]).ShouldBeTrue();
            node.Ledger.Find([Worker])!.EndReason.ShouldBeNull();
            await TellEndAsync(node);

            node.Delivery.Calls.ShouldBe([$"resume {AgentRows.SessionB}"]);
            _log.ToString().ShouldContain("outcome=resumed");
            _log.ToString().ShouldNotContain("owner ended");
            _dropped.ShouldBeEmpty();
            node.Ledger.Find([Worker])!.ResumeMark.ShouldBeNull();
        }
        finally
        {
            release.SetResult();
        }
    }

    [Fact]
    public async Task AnUnmarkedSessionInTheSameStateIsStillOwnerEnded()
    {
        var node = await RestartAsync();
        node.Ledger.LeftMidResume([Worker]).ShouldBeFalse();

        await TellEndAsync(node);

        node.Delivery.Calls.ShouldBeEmpty();
        _log.ToString().ShouldContain("outcome=owner ended");
    }
}
