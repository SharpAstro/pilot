using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>What every message about a job's log must hold (#1730): it names the command that reads the log, which a worker's allow rules cover, and not the path alone.</summary>
internal static class LogReadable
{
    public static void NamesTheCommand(string told, JobRow job)
    {
        told.ShouldContain($"`pilot job {job.Id} log`");
        told.ShouldContain($"`pilot job {job.Id} log --grep <pattern>`");
        // The path, outside a worker's plane, is never the way it is told to read the output.
        told.ShouldNotContain(job.LogPath);
        // The wording says "output" once per clause, not "The whole output: ... prints the whole output".
        told.ShouldNotContain("whole output:");
        // The command runs under the 'pilot job' verb rule a worker's settings carry, so it is read without a prompt.
        ClaudePermissions.Rules(Path.Combine(Path.GetTempPath(), "pilot-node.exe")).ShouldContain(ClaudePermissions.Rule("Bash", "pilot job"));
    }
}

/// <summary>A worker told a job ended is given the command that reads its log, which its allow rules cover, not a path outside its plane (#1730).</summary>
public sealed class JobLogReadableTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("logread-").FullName;
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly JobRunner _jobs;
    private readonly List<string> _said = [];

    public JobLogReadableTests()
    {
        _jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            Say = (command, _) =>
            {
                _said.Add(command.Args[0]);
                return Task.FromResult(_state.Complete(command, null, way: SayWays.Relayed));
            },
        };
        _state.PutSession(new SessionRow
        {
            Id = "w0000001", SessionId = "w0000001-0000-4000-8000-000000000000", Name = "de1-logread-w1", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0, State = SessionState.Idle,
            LastResponseAt = DateTimeOffset.UtcNow.AddHours(-1), StartedAt = DateTimeOffset.UtcNow.AddHours(-2),
        });
    }

    public void Dispose()
    {
        _jobs.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            TestDirs.DeleteTree(_root);
        }
        catch (IOException)
        {
        }
    }

    private JobRow Ended(string id, JobState state = JobState.Succeeded, int? exit = 0)
    {
        var now = DateTimeOffset.UtcNow;
        return new JobRow
        {
            Id = id, Command = "echo hi", Cwd = _root, Owner = "w0000001", State = state, ExitCode = exit,
            LogPath = Path.Combine(_root, $"{id}.log"), Timeout = TimeSpan.FromMinutes(1), StartedAt = now.AddMinutes(-2), EndedAt = now.AddMinutes(-1),
        };
    }

    [Fact]
    public async Task TheEndMessageNamesTheLogCommandAndThePermissionRulesAllowIt()
    {
        var row = Ended("j1");
        _state.PutJob(row);
        await _jobs.TellAsync(row, TestContext.Current.CancellationToken);

        var told = _said.ShouldHaveSingleItem();
        LogReadable.NamesTheCommand(told, row);
        told.ShouldContain("`pilot job j1 log` prints the whole output");
    }

    [Fact]
    public void TheBenchJobLineNamesTheLogCommand()
    {
        foreach (var job in new[] { Ended("j2"), Ended("j3", JobState.Failed, 1) })
        {
            var line = BenchRun.JobLine(job);

            LogReadable.NamesTheCommand(line, job);
            line.ShouldStartWith($"Job {job.Id} ");
        }
    }
}

/// <summary>The repeat of an end tell an idle owner did not act on, and the redo of a tell that fell in an outage, name the log command too (#1730).</summary>
public sealed class JobLogReadableTestsOfRepeat : IDisposable
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly TimeSpan After = TimeSpan.FromMinutes(4);
    private readonly string _root = Directory.CreateTempSubdirectory("logrepeat-").FullName;
    private readonly Clock _clock = new(new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.Zero));
    private readonly NodeState _state;
    private readonly TurnOutage _outage;
    private readonly JobRunner _jobs;
    private readonly List<string> _said = [];

    public JobLogReadableTestsOfRepeat()
    {
        _state = new NodeState(new InMemoryJournal(), _clock);
        _outage = new TurnOutage(_state);
        _jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), _clock)
        {
            RetellAfter = After,
            Outage = _outage,
            Say = (command, _) =>
            {
                _said.Add(command.Args[0]);
                return Task.FromResult(_state.Complete(command, null, way: SayWays.Relayed));
            },
            EndedForGood = _ => false,
            EndedAfterTurn = _ => false,
            LastCommandAt = _ => null,
        };
        _state.PutFlight(new FlightRow
        {
            Code = "LGR1", Repo = "r", RepoPath = "/r", Issue = 1, Branch = "flight/lgr1", Worktree = "/r/w", Base = "main", State = FlightState.Flying, CreatedAt = _clock.GetUtcNow(),
        });
        _state.PutLeg(new LegRow { Flight = "LGR1", Name = "one", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
        Session(_clock.GetUtcNow().AddHours(-1));
    }

    private void Session(DateTimeOffset lastResponse) =>
        _state.PutSession(new SessionRow
        {
            Id = "w0000001", SessionId = "w0000001-0000-4000-8000-000000000000", Name = "de1-logrepeat-w1", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.Worker, Flight = "LGR1", Leg = "one", ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0, State = SessionState.Idle,
            LastResponseAt = lastResponse, StartedAt = _clock.GetUtcNow().AddHours(-2),
        });

    public void Dispose()
    {
        _jobs.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            TestDirs.DeleteTree(_root);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task TheRepeatNamesTheLogCommand()
    {
        var now = _clock.GetUtcNow();
        var row = new JobRow
        {
            Id = "j1", Command = "echo hi", Cwd = _root, Owner = "w0000001", State = JobState.Succeeded, ExitCode = 0,
            LogPath = Path.Combine(_root, "j1.log"), Timeout = TimeSpan.FromMinutes(1), StartedAt = now.AddMinutes(-2), EndedAt = now.AddMinutes(-1),
        };
        _state.PutJob(row);
        await _jobs.TellAsync(row, TestContext.Current.CancellationToken);
        _said.Clear();

        _clock.Advance(After);
        (await _jobs.RetellSilentAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();

        var told = _said.ShouldHaveSingleItem();
        told.ShouldStartWith("Repeat:");
        LogReadable.NamesTheCommand(told, row);
    }

    [Fact]
    public async Task TheOutageRedoNamesTheLogCommand()
    {
        // The JobRetellTests outage timeline: the login changes, the job is told inside the outage, the session takes a turn again, and the tell is redone.
        _outage.AccountChanged(_clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(1));
        var now = _clock.GetUtcNow();
        var row = new JobRow
        {
            Id = "j1", Command = "echo hi", Cwd = _root, Owner = "w0000001", State = JobState.Succeeded, ExitCode = 0,
            LogPath = Path.Combine(_root, "j1.log"), Timeout = TimeSpan.FromMinutes(1), StartedAt = now.AddMinutes(-2), EndedAt = now.AddMinutes(-1),
            Told = true, ToldAt = now, ToldWay = SayWays.Relayed,
        };
        _state.PutJob(row);
        _clock.Advance(TimeSpan.FromMinutes(2));
        Session(_clock.GetUtcNow());
        _outage.Look(_state.Sessions(), _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromSeconds(1));

        (await _jobs.TellUntoldAsync(null, TestContext.Current.CancellationToken)).ShouldBeTrue();

        var told = _said.ShouldHaveSingleItem();
        told.ShouldStartWith("Redo:");
        LogReadable.NamesTheCommand(told, row);
        told.ShouldContain("`pilot job j1 log` prints the whole output");
    }
}

/// <summary>The notice of a job that has a build error and runs on names the log command for the output so far (#1730). On the fake launcher: no real process.</summary>
[Collection(JobsCollection.Name)]
public sealed class JobLogReadableTestsWhileRunning : JobTestsBase
{
    private const string BuildLine = "/w/App.cs(3,5): error CS1656: Cannot assign to 'x' because it is a method group [/w/App.csproj]";

    [Fact]
    public async Task TheRunsOnNoticeNamesTheLogCommand()
    {
        // A Working owner is told at once, with no hold.
        _state.PutSession(_state.Sessions().Single(s => s.Id == "a1b2c3d4") with { State = SessionState.Working });
        UseFake();
        var (jobs, _, _, _) = Idle();
        jobs.Say = (command, _) =>
        {
            _said.Enqueue(command);
            return Task.FromResult(_state.Complete(command, null));
        };
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds(BuildLine));
        var id = Hand(jobs, "dotnet build");

        await When(() => _said.Count == 1, "no early notice came at once");

        var told = _said.Single().Args[0];
        told.ShouldContain("runs on");
        told.ShouldContain("`pilot job " + id + " log` prints the output so far");
        LogReadable.NamesTheCommand(told, _state.Jobs().Single(j => j.Id == id));
        Fake.Exit(id, 1);
    }
}
