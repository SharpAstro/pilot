using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// <c>claude stop</c> returns, and <c>claude agents</c> drops the session's pid, while its process is still exiting. A resume in that gap
/// finds the session "already running in the background" and starts a copy on the person's defaults (<c>--model opus</c>, no name, no MCP
/// config). On DE1 29 of 496 resumes did so from 2026-11-30 to 12-01, among them #1563's fixer 3ae0b115, woken as 541a1a11 on Opus at
/// xhigh; a probe with two haiku sessions showed the copy at once after the stop and the session woken in place once its process was gone.
/// A resume now waits for the process the session had just before its stop.
/// </summary>
public sealed class ResumeAfterStopTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static long Recent => DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();

    private static readonly WorkerStart Start = new WorkerStart("de1-fix-pilot-1563", "/r/pilot", "pil1563", "b", "sonnet", "medium");

    private readonly TempProfile _profile = new TempProfile();
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly StartOptionsBook _book = new StartOptionsBook();
    private readonly SessionTracker _tracker;
    private readonly FakeSessionDelivery _delivery;

    public ResumeAfterStopTests()
    {
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance)
        {
            Starts = _book,
        };
        _delivery = new FakeSessionDelivery(_agents);
        _book.Record(new SessionStartOptions(Start.Name, AgentRows.SessionB[..8], [.. ClaudeWorkerLauncher.SessionArguments(Start)]));
    }

    public void Dispose() => _profile.Dispose();

    private string Cwd => _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    /// <summary>An idle worker on the model and effort it was started on, with process <paramref name="pid"/>.</summary>
    private async Task<SessionRow> IdleAsync(int pid)
    {
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionB), Lines.Assistant("m1", input: 10, output: 100, model: "claude-sonnet-5-5", effort: "medium"));
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", pid: pid, status: "idle", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        return _state.Sessions().Single();
    }

    private static CommandRequest Say(SessionRow row) =>
        new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = ["j11196 succeeded"], Who = "node" };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASayWaitsForTheProcessTheSessionHadBeforeItsStopThoughTheListingDroppedIt(bool gone)
    {
        var row = await IdleAsync(4242);
        // After the stop the listing shows the session with no process, as claude agents does while that process still exits.
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", cwd: Cwd, startedAt: Recent));
        IReadOnlyList<string>? callsWhenChecked = null;
        var seen = new List<int>();
        var messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), _book)
        {
            WaitGone = (pid, _, _) => { seen.Add(pid); callsWhenChecked = _delivery.Calls; return Task.FromResult(gone); },
            GoneWait = TimeSpan.FromMilliseconds(300),
        };

        var result = await messenger.SayAsync(Say(row), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        seen.ShouldBe([4242], "the pid the session had just before its stop is waited on");
        callsWhenChecked.ShouldNotBeNull().ShouldBe([$"stop {AgentRows.SessionB}"], "the wait comes after the stop and before any resume");
        if (gone)
        {
            _delivery.Resumes.ShouldHaveSingleItem().SessionId.ShouldBe(AgentRows.SessionB);
            _delivery.Relays.ShouldBeEmpty();
        }
        else
        {
            _delivery.Resumes.ShouldBeEmpty("a resume while 4242 still exits starts a copy on the person's defaults");
            _delivery.Relays.ShouldHaveSingleItem().DirectOnly.ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDeliverysOwnStopBeforeAResumeWaitsForTheStoppedProcess_ForAPidThatAppearsAfterTheMessengersCheck(bool gone)
    {
        var agents = new FakeClaudeAgents
        {
            Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "probe-done", "done", pid: 4242, status: "idle", cwd: Cwd, startedAt: Recent)),
        };
        var seen = new List<int>();
        var delivery = new StopThenResumeDelivery(agents, Cwd, Recent)
        {
            WaitExit = (pid, _, _) => { seen.Add(pid); return Task.FromResult(gone); },
        };
        var request = new ResumeRequest(AgentRows.SessionB, "probe-done", _profile.Folder, "again");

        if (gone)
        {
            (await delivery.ResumeAsync(request, Ct)).ShouldBe(AgentRows.SessionB);
            delivery.Resumes.ShouldBe(1);
        }
        else
        {
            var refused = await Should.ThrowAsync<SessionDeliveryException>(() => delivery.ResumeAsync(request, Ct));
            refused.Message.ShouldContain("process 4242 still runs after its stop");
            delivery.Resumes.ShouldBe(0, "no resume while the stopped process still exits");
        }
        delivery.Stops.ShouldBe(1);
        seen.ShouldBe([4242]);
    }

    private async Task<List<int>> SayWithListingsAsync(int idlePid, int? pidAtResume, Func<int, bool> gone)
    {
        var row = await IdleAsync(idlePid);
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", pid: pidAtResume, cwd: Cwd, startedAt: Recent));
        var seen = new List<int>();
        var messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), _book)
        {
            WaitGone = (pid, _, _) => { seen.Add(pid); return Task.FromResult(gone(pid)); },
            GoneWait = TimeSpan.FromMilliseconds(300),
        };
        (await messenger.SayAsync(Say(row), Ct)).Ok.ShouldBeTrue();
        return seen;
    }

    [Fact]
    public async Task ADifferentPidAfterTheStopIsWaitedOnToo_AndTheOneBeforeItStillRefuses()
    {
        var seen = await SayWithListingsAsync(4242, 5151, pid => pid != 4242);
        // 5151 is waited on first and passes; 4242, the one the session had before its stop, then refuses.
        seen.ShouldBe([5151, 4242]);
        _delivery.Resumes.ShouldBeEmpty();
        _delivery.Relays.ShouldHaveSingleItem().DirectOnly.ShouldBeTrue();
    }

    [Fact]
    public async Task TheSamePidOnBothSidesOfTheStopIsWaitedOnOnce()
    {
        var seen = await SayWithListingsAsync(4242, 4242, _ => true);
        seen.ShouldBe([4242]);
        _delivery.Resumes.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ASayRightAfterTheNodeEndedTheSessionWaitsForTheProcessThatEndHadStopped()
    {
        var row = await IdleAsync(4242);
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "done", cwd: Cwd, startedAt: Recent));
        var seen = new List<int>();
        var messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), _book)
        {
            WaitGone = (pid, _, _) => { seen.Add(pid); return Task.FromResult(true); },
            GoneWait = TimeSpan.FromMilliseconds(300),
        };
        var end = new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(row.Id), Args = ["done with it"], Who = "node" };
        (await messenger.EndAsync(end, Ct)).Ok.ShouldBeTrue();
        await _tracker.PollAsync(Ct);
        _state.Sessions().Single().State.ShouldBe(SessionState.Ended);

        (await messenger.SayAsync(Say(row), Ct)).Ok.ShouldBeTrue();

        seen.ShouldBe([4242], "the ended row's listing has no pid, so the one the end stopped is the one waited on");
        _delivery.Resumes.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ASayAfterARefusedWaitWaitsOnTheSameProcessAgain_AndTheRefusalIsSaidAndLogged()
    {
        var row = await IdleAsync(4242);
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", cwd: Cwd, startedAt: Recent));
        _delivery.RelayFailure = new SessionDeliveryException("no live process has its session record");
        var seen = new List<int>();
        var log = new StringWriter();
        var messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), _book)
        {
            WaitGone = (pid, _, _) => { seen.Add(pid); return Task.FromResult(false); },
            GoneWait = TimeSpan.FromMilliseconds(300),
            Timings = new SendTimings(TimeProvider.System, log),
        };

        var first = await messenger.SayAsync(Say(row), Ct);
        // The listing still reads the session idle, with the pid already dropped, as it does while the stopped process exits.
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", status: "idle", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        _state.Sessions().Single().State.ShouldBe(SessionState.Idle);
        var second = await messenger.SayAsync(Say(row), Ct);

        first.Ok.ShouldBeFalse();
        first.Error.ShouldNotBeNull().ShouldContain("was not resumed");
        second.Ok.ShouldBeFalse();
        seen.ShouldBe([4242, 4242], "the retry waits on the process that refused, though the listing no longer shows its pid");
        _delivery.Resumes.ShouldBeEmpty("no resume while 4242 still exits");
        log.ToString().ShouldContain("timing: stop-exit target=");
        log.ToString().ShouldContain("pid=4242 exited=False");
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(31, false)]
    public async Task TheStoppedPidIsWaitedOnOnlyWhileItsMemoryLasts_ThenItMayBeAnotherProcessAndIsDropped(int secondsAfterTheStop, bool waitedOn)
    {
        var row = await IdleAsync(4242);
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", cwd: Cwd, startedAt: Recent));
        // The refused wait falls back to a direct relay, which fails as it does with no live process.
        _delivery.RelayFailure = new SessionDeliveryException("no live process has its session record");
        var clock = new MovableClock();
        var seen = new List<int>();
        var exits = false;
        var messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), _book)
        {
            // A fake: no real process, so the test runs in milliseconds. The first wait refuses, which remembers the pid.
            WaitGone = (pid, _, _) => { seen.Add(pid); return Task.FromResult(exits); },
            // The memory is GoneWait plus 30 s, so 300 ms puts its end between 29 s and 31 s.
            GoneWait = TimeSpan.FromMilliseconds(300),
            Clock = clock,
        };

        (await messenger.SayAsync(Say(row), Ct)).Ok.ShouldBeFalse();
        seen.ShouldBe([4242]);
        // The listing still reads the session idle, with the pid already dropped, as it does while the stopped process exits.
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", status: "idle", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        _state.Sessions().Single().State.ShouldBe(SessionState.Idle);

        exits = true;
        seen.Clear();
        clock.Advance(TimeSpan.FromSeconds(secondsAfterTheStop));
        (await messenger.SayAsync(Say(row), Ct)).Ok.ShouldBeTrue();

        if (waitedOn)
        {
            seen.ShouldBe([4242], "inside its memory the pid is still taken for the stopped process");
        }
        else
        {
            seen.ShouldBeEmpty("past its memory the pid may belong to another process, so it is dropped and not waited on");
        }
        _delivery.Resumes.ShouldHaveSingleItem();
    }

    /// <summary>A clock that only moves when told to.</summary>
    private sealed class MovableClock : TimeProvider
    {
        private DateTimeOffset _now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>A delivery whose <c>claude stop</c> succeeds and drops the pid from the listing at once, and whose resume wakes the session in place.</summary>
    private sealed class StopThenResumeDelivery(FakeClaudeAgents agents, string cwd, long startedAt) : ClaudeCliDelivery(agents, Path.GetTempPath())
    {
        public int Stops { get; private set; }

        public int Resumes { get; private set; }

        protected override Task<ClaudeRun> RunStopAsync(string job, CancellationToken cancellationToken)
        {
            Stops++;
            agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "probe-done", "stopped", cwd: cwd, startedAt: startedAt));
            return Task.FromResult(new ClaudeRun(0, $"stopped {job}", ""));
        }

        protected override Task<ClaudeRun> RunResumeAsync(IReadOnlyList<string> args, ResumeRequest request, CancellationToken cancellationToken)
        {
            Resumes++;
            agents.Json = AgentRows.List(AgentRows.Background(request.SessionId, "probe-done", "working", pid: 5151, status: "busy", cwd: cwd, startedAt: startedAt));
            return Task.FromResult(new ClaudeRun(0, "backgrounded · " + request.SessionId[..8], ""));
        }
    }
}
