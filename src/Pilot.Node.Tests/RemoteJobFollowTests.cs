using System.Collections.Concurrent;
using System.Threading.Channels;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node follows each mirror row on the peer that runs its job (pilot #229): the row keeps what the peer says, its owner is told once when the job ends there, with the last
/// lines read from the peer, and a peer that stays silent past the row's timeout ends it failed. In-memory node state, a fake peer whose job stream the test drives, and a
/// clock the test advances (<see cref="TimerTime"/> fires a timer when it is advanced past it). No real process, network or wall clock.
/// </summary>
public sealed class RemoteJobFollowTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Noon = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(10); // a ceiling a busy machine does not reach, never a pace

    private const string OwnerId = "a1b2c3d4";
    private const string OwnerName = "se1-tia1-parser";

    private readonly string _root = Directory.CreateTempSubdirectory("remote-follow-").FullName;
    private readonly TimerTime _clock = new(Noon);
    private readonly NodeState _state;
    private readonly StateChanges _changes;
    private readonly IDisposable _feed;
    private readonly JobRunner _jobs;
    private readonly FakePeer _peer = new();
    private readonly ConcurrentQueue<CommandRequest> _said = new();
    private RemoteJobs? _follow;

    /// <summary>Held while set, so a test sees the tell begun and the row not yet told.</summary>
    private TaskCompletionSource? _sayGate;

    private readonly TaskCompletionSource _saying = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RemoteJobFollowTests()
    {
        _state = new NodeState(new InMemoryJournal(), _clock);
        (_changes, _feed) = StateChanges.Watch(_state);
        _jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), _clock)
        {
            Fleet = () => new ListFleet(_peer),
            Say = async (command, _) =>
            {
                _said.Enqueue(command);
                _saying.TrySetResult();
                _changes.Changed();
                if (_sayGate is { } gate)
                {
                    await gate.Task;
                }
                return _state.Complete(command, null);
            },
        };
        _state.PutSession(new SessionRow
        {
            Id = OwnerId, SessionId = OwnerId + "-0000-4000-8000-000000000000", Name = OwnerName, Kind = SessionKind.Background, Cwd = _root, Role = SessionRole.Worker,
            Flight = "TIA1", Leg = "parser", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, LastResponseAt = Noon, StartedAt = Noon,
        });
    }

    public void Dispose()
    {
        _follow?.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        _follow?.Dispose();
        _jobs.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        _feed.Dispose();
        try
        {
            TestDirs.DeleteTree(_root);
        }
        catch (IOException)
        {
        }
    }

    private sealed class ListFleet(params IFleetPeer[] peers) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => peers;
    }

    /// <summary>A peer whose job stream the test drives: what is pushed arrives, a drop ends the stream, and a peer that is down refuses to open one.</summary>
    private sealed class FakePeer : IFleetPeer
    {
        private readonly object _gate = new();
        private readonly List<(Func<bool> Condition, TaskCompletionSource Done)> _waiters = [];
        private Channel<PeerJobRows>? _current;

        public string Name => "BB1";

        public string Endpoint => "bb1.local:47731";

        public bool HasGrant => true;

        public string? HeldAs { get; set; } = "a-token";

        public int Opened { get; private set; }

        /// <summary>The position each open was given, in order.</summary>
        public List<PeerStreamPoint?> Positions { get; } = [];

        public Exception? FindThrows { get; set; }

        public int Open { get; private set; }

        public bool Down { get; set; }

        public string[] Lines { get; set; } = [];

        public Exception? LinesThrow { get; set; }

        public int LineReads { get; private set; }

        public TaskCompletionSource? LinesGate { get; set; }

        public Dictionary<string, JobRow> History { get; } = [];

        public int FindCalls { get; private set; }

        public List<string> Cancels { get; } = [];

        public string? CancelRefusal { get; set; }

        public Exception? CancelThrows { get; set; }

        /// <summary>What the peer answers a handed-over run with: the id it made.</summary>
        public string Makes { get; set; } = "j9";

        /// <summary>Run as the peer takes a handed-over run, before it answers: what its open stream delivers before the mirror row is put.</summary>
        public Action? Taking { get; set; }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Taking?.Invoke();
            return Task.FromResult(new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Seq = 0, Ok = true, Made = Makes });
        }

        public async IAsyncEnumerable<PeerJobRows> JobsAsync(PeerStreamPoint? after, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Channel<PeerJobRows> channel;
            lock (_gate)
            {
                Opened++;
                Positions.Add(after);
                if (Down)
                {
                    Release();
                    throw new HttpRequestException("connection refused");
                }
                // The waiters are looked at once the stream is whole: between the two counts a test waiting for "opened twice, one open" would go on while the stream
                // before this one is still open, and push to that one or before it has let go.
                channel = _current = Channel.CreateUnbounded<PeerJobRows>();
                Open++;
                Release();
            }
            try
            {
                await foreach (var rows in channel.Reader.ReadAllAsync(cancellationToken))
                {
                    yield return rows;
                }
            }
            finally
            {
                lock (_gate)
                {
                    Open--;
                    Release();
                }
            }
        }

        public async Task<string[]> JobLastLinesAsync(string remoteId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                LineReads++;
                Release();
            }
            if (LinesGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            return LinesThrow is { } thrown ? throw thrown : Lines;
        }

        public Task<JobRow?> FindJobAsync(string remoteId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                FindCalls++;
                Release();
            }
            return FindThrows is { } thrown ? Task.FromException<JobRow?>(thrown) : Task.FromResult(History.GetValueOrDefault(remoteId));
        }

        public Task<CommandResult> CancelJobAsync(string remoteId, string who, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Cancels.Add(remoteId);
                Release();
            }
            if (CancelThrows is { } thrown)
            {
                throw thrown;
            }
            return Task.FromResult(new CommandResult { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(remoteId), Who = who, Seq = 0, Ok = CancelRefusal is null, Error = CancelRefusal });
        }

        private Channel<PeerJobRows> Stream => _current ?? throw new InvalidOperationException("no stream has been opened");

        public void Push(params JobRow[] rows) => Stream.Writer.TryWrite(new PeerJobRows(rows, Snapshot: false));

        public void Snapshot(params JobRow[] rows) => Stream.Writer.TryWrite(new PeerJobRows(rows, Snapshot: true));

        public void Drop() => Stream.Writer.TryComplete(new IOException("connection reset"));

        /// <summary>Ends the open stream with <paramref name="thrown"/>, or closes it from the peer's side when null.</summary>
        public void End(Exception? thrown) => Stream.Writer.TryComplete(thrown);

        /// <summary>The changed rows of the event numbered <paramref name="seq"/>; none for an event about no job, or a quiet stream.</summary>
        public void PushAt(long seq, params JobRow[] rows) => Stream.Writer.TryWrite(new PeerJobRows(rows, Snapshot: false, At(seq)));

        public void SnapshotAt(long seq, params JobRow[] rows) => Stream.Writer.TryWrite(new PeerJobRows(rows, Snapshot: true, At(seq)));

        public static PeerStreamPoint At(long seq) => new("run-1", seq);

        /// <summary>Completes once <paramref name="condition"/> holds of the peer, looked at each change of it.</summary>
        public Task When(Func<bool> condition)
        {
            lock (_gate)
            {
                if (condition())
                {
                    return Task.CompletedTask;
                }
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((condition, done));
                return done.Task;
            }
        }

        private void Release()
        {
            foreach (var waiter in _waiters.Where(w => w.Condition()).ToList())
            {
                _waiters.Remove(waiter);
                waiter.Done.TrySetResult();
            }
        }
    }

    private RemoteJobs Follow(Func<string, bool>? isAway = null, TimeSpan? maxBackoff = null)
    {
        _follow = new RemoteJobs(_state, _jobs, () => new ListFleet(_peer), _clock, isAway)
        {
            Rescan = TimeSpan.FromSeconds(30),
            Backoff = TimeSpan.FromSeconds(1),
            MaxBackoff = maxBackoff ?? TimeSpan.FromSeconds(4),
        };
        return _follow;
    }

    private static JobRow Mirror(string id = "j7", string remote = "j9", JobState state = JobState.Running, TimeSpan? timeout = null) => new()
    {
        Id = id, Node = "BB1", RemoteId = remote, Command = "dotnet test", Cwd = "/data/tia", Owner = OwnerId, OwnerName = OwnerName, Flight = "TIA1", Leg = "parser",
        Kind = JobKind.Run, State = state, Step = "handed to BB1, which runs it as " + remote, LogPath = "", Timeout = timeout ?? TimeSpan.FromMinutes(30), StartedAt = Noon, QueuedAt = Noon,
    };

    private static JobRow There(JobState state, string id = "j9", string? step = null, int? exit = null, string? error = null) => new()
    {
        Id = id, Command = "dotnet test", Cwd = "/data/tia", Kind = JobKind.Run, State = state, Step = step, ExitCode = exit, Error = error, LogPath = "/peer/logs/" + id + ".log",
        Timeout = TimeSpan.FromMinutes(30), StartedAt = Noon.AddSeconds(5),
        EndedAt = state is JobState.Queued or JobState.Running ? null : Noon.AddMinutes(3),
    };

    private JobRow Row(string id = "j7") => _state.Jobs().Single(j => j.Id == id);

    private Task Until(Func<bool> condition, string what) => _changes.UntilAsync(condition, Ceiling, Ct, what);

    private Task Told(string id = "j7") => Until(() => Row(id).Told, "the owner's tell");

    private async Task StartedAndOpenAsync(RemoteJobs follow)
    {
        await follow.StartAsync(Ct);
        await _peer.When(() => _peer.Open == 1).WaitAsync(Ceiling, Ct);
    }

    private static string TextOf(CommandRequest say) => (say.Args ?? []).Single();

    private static string Silent(DateTimeOffset since) => $"BB1 not answering since {since.ToLocalTime():HH:mm}";

    /// <summary>The open stream ends, the backoff passes and the stream opened again is waited for.</summary>
    private async Task ReopenAsync(RemoteJobs follow, Exception? ending)
    {
        var next = _peer.Opened + 1;
        _peer.End(ending);
        // The rescan's timer and the backoff's.
        await _clock.WhenWaiting(2).WaitAsync(Ceiling, Ct);
        _clock.Advance(follow.Backoff);
        await _peer.When(() => _peer.Opened == next && _peer.Open == 1).WaitAsync(Ceiling, Ct);
    }

    [Fact]
    public async Task AJobThatRunsThenEndsOnThePeerMovesTheMirrorRowAndTellsItsOwnerOnceWithItsLastLinesAndTheCommandToReadAllOfThem()
    {
        _state.PutJob(Mirror(state: JobState.Queued));
        // The owner is an idle worker on its leg: LegWatch must not nudge it while the job is open on the peer.
        var nudged = new ConcurrentQueue<CommandRequest>();
        var watch = new LegWatch(_state, (command, _) => { nudged.Enqueue(command); return Task.FromResult(_state.Complete(command, null)); }, _clock) { Pilot = "pilot --node-socket \"/tmp/n.sock\"" };
        _state.PutLeg(new LegRow
        {
            Flight = "TIA1", Name = "parser", Order = 1, Goal = "Parse it", DoneWhen = "It parses", Checklist = [new CheckItem { Text = "Test it" }],
            State = LegState.Flying, Worker = OwnerName, WorkerJob = OwnerId, StartedAt = Noon,
        });
        var follow = Follow();
        await StartedAndOpenAsync(follow);

        _peer.Snapshot(There(JobState.Queued, step: "waits for a slot"));
        await Until(() => Row().Step == "waits for a slot", "the peer's queued step");
        _peer.Push(There(JobState.Running, step: "Passed 5 of 20") with { TestsDone = 5, TestsTotal = 20, TestsFailed = 1, FirstTestFailed = "Parser.Eats", Progress = new JobProgress { Done = 5, Total = 20, Unit = "tests", Source = JobProgress.SourceTests } });
        await Until(() => Row().State == JobState.Running, "the running state");
        var running = Row();
        (running.Step, running.TestsDone, running.TestsTotal, running.TestsFailed, running.FirstTestFailed, running.StartedAt).ShouldBe(("Passed 5 of 20", 5, 20, 1, "Parser.Eats", Noon.AddSeconds(5)));
        running.Progress.ShouldNotBeNull().Words().ShouldBe("5/20 tests", "the mirror row carries the peer's reading");
        // Its own id, node, remote id and owner stay.
        (running.Id, running.Node, running.RemoteId, running.Owner, running.Flight, running.Leg).ShouldBe(("j7", "BB1", "j9", OwnerId, "TIA1", "parser"));

        foreach (var _ in Enumerable.Range(0, 4))
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            await watch.LookAsync(Ct);
        }
        nudged.ShouldBeEmpty();
        _said.ShouldBeEmpty();

        _peer.Lines = ["Build succeeded.", "Passed! Failed: 0, Passed: 20"];
        _peer.Push(There(JobState.Succeeded, step: "done", exit: 0));
        await Told();

        var ended = Row();
        (ended.State, ended.ExitCode, ended.EndedAt, ended.Told).ShouldBe((JobState.Succeeded, 0, Noon.AddMinutes(3), true));
        var say = _said.ShouldHaveSingleItem();
        var text = TextOf(say);
        text.ShouldContain("Your job j7");
        text.ShouldContain("succeeded");
        text.ShouldContain("Build succeeded.");
        text.ShouldContain("Passed! Failed: 0, Passed: 20");
        text.ShouldContain("`pilot job j9 log --node BB1`");
        text.ShouldNotContain("pilot job j7 log");
        _peer.LineReads.ShouldBe(1);

        // Said again by the peer, or swept: told once.
        _peer.Push(There(JobState.Succeeded, step: "done", exit: 0));
        (await _jobs.TellUntoldAsync(null, Ct)).ShouldBeFalse();
        _said.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheUntoldSweepNeverTellsAnEndedMirrorRowWhileItsEndIsBeingToldAndItIsToldOnce()
    {
        _state.PutJob(Mirror());
        _sayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _peer.Lines = ["the last line"];
        var follow = Follow();
        await StartedAndOpenAsync(follow);

        _peer.Snapshot(There(JobState.Failed, exit: 1, error: "exit 1"));
        await _saying.Task.WaitAsync(Ceiling, Ct);

        // The row is ended and not yet told, and its tell is begun: the sweep leaves it.
        Row().EndedAt.ShouldNotBeNull();
        Row().Told.ShouldBeFalse();
        (await _jobs.TellUntoldAsync(null, Ct)).ShouldBeFalse();
        _said.Count.ShouldBe(1);

        _sayGate.SetResult();
        await Told();
        (await _jobs.TellUntoldAsync(null, Ct)).ShouldBeFalse();
        var text = TextOf(_said.ShouldHaveSingleItem());
        text.ShouldContain("failed: exit 1");
        text.ShouldContain("the last line");
    }

    [Fact]
    public async Task AnEndedMirrorRowIsNotToldByTheSweepBeforeItsLinesAreRead()
    {
        _state.PutJob(Mirror());
        _peer.LinesGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _peer.Lines = ["from the peer"];
        var follow = Follow();
        await StartedAndOpenAsync(follow);

        _peer.Snapshot(There(JobState.Succeeded, exit: 0));
        await _peer.When(() => _peer.LineReads == 1).WaitAsync(Ceiling, Ct);

        // The lines are being read: the row is not ended yet, so nothing can tell it.
        Row().EndedAt.ShouldBeNull();
        (await _jobs.TellUntoldAsync(null, Ct)).ShouldBeFalse();
        _said.ShouldBeEmpty();

        _peer.LinesGate.SetResult();
        await Told();
        TextOf(_said.ShouldHaveSingleItem()).ShouldContain("from the peer");
    }

    [Fact]
    public async Task AStreamDroppedAndResumedStillDeliversAnEndThatCameWhileItWasDown()
    {
        _state.PutJob(Mirror());
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.Snapshot(There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");

        // The stream drops; while it is down the peer does not answer and the row says since when.
        _peer.Down = true;
        _peer.Drop();
        await _clock.WhenWaiting(2);
        await Until(() => Row().Step is { } step && step.StartsWith("BB1 not answering since", StringComparison.Ordinal), "the row's step saying the peer is silent");
        Row().Step.ShouldBe($"BB1 not answering since {Noon.ToLocalTime():HH:mm}");
        Row().State.ShouldBe(JobState.Running);

        // The job ended on the peer meanwhile: the stream opened again begins with a snapshot that holds it ended.
        _peer.Down = false;
        _peer.Lines = ["end came while down"];
        _clock.Advance(follow.Backoff);
        await _peer.When(() => _peer.Open == 1 && _peer.Opened >= 2).WaitAsync(Ceiling, Ct);
        _peer.Snapshot(There(JobState.Succeeded, exit: 0));
        await Told();

        _peer.Opened.ShouldBe(2);
        TextOf(_said.ShouldHaveSingleItem()).ShouldContain("end came while down");
    }

    [Fact]
    public async Task APeerConnectedOrPairedAnewGetsItsJobStreamOpenedAgain()
    {
        _state.PutJob(Mirror());
        var follow = Follow();
        await StartedAndOpenAsync(follow);

        await follow.LookAsync(Ct);
        _peer.Opened.ShouldBe(1, "nothing held for it has changed");

        _peer.HeldAs = "a-pairing";
        await follow.LookAsync(Ct);

        await _peer.When(() => _peer.Opened == 2 && _peer.Open == 1).WaitAsync(Ceiling, Ct);
    }

    [Fact]
    public async Task APeerHeardAgainThatSaysNoStepClearsTheSilenceFromTheRow()
    {
        _state.PutJob(Mirror(state: JobState.Queued));
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.Snapshot(There(JobState.Queued));
        await Until(() => Row().State == JobState.Queued && _peer.Open == 1, "the queued row");

        _peer.Down = true;
        _peer.Drop();
        await _clock.WhenWaiting(2);
        await Until(() => Row().Step is { } step && step.StartsWith("BB1 not answering since", StringComparison.Ordinal), "the row saying the peer is silent");

        // Back, and its row for the job, still queued there, has no step: the silence goes and the row says the hand-over again.
        _peer.Down = false;
        _clock.Advance(follow.Backoff);
        await _peer.When(() => _peer.Open == 1 && _peer.Opened >= 2).WaitAsync(Ceiling, Ct);
        _peer.Snapshot(There(JobState.Queued));
        await Until(() => Row().Step == "handed to BB1, which runs it as j9", "the hand-over step back");
        Row().State.ShouldBe(JobState.Queued);
    }

    [Fact]
    public async Task AJobHandedOverWhileItsPeersStreamIsOpenIsSettledEvenWhenItsRowsCameBeforeTheMirrorRow()
    {
        _state.PutJob(Mirror());
        _peer.History["j10"] = There(JobState.Succeeded, id: "j10", exit: 0);
        _peer.Lines = ["the short one"];
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.Snapshot(There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the first job running");

        // A second job, so short that the open stream delivers its whole run before the hand-over has put its mirror row.
        _peer.Makes = "j10";
        _peer.Taking = () =>
        {
            _peer.Push(There(JobState.Queued, id: "j10"));
            _peer.Push(There(JobState.Succeeded, id: "j10", exit: 0));
        };
        var handed = await _jobs.HandOverAsync(new CommandRequest
        {
            Verb = Verbs.Run, Target = Verbs.SessionTarget(OwnerId), Args = [Verbs.PeerArg, "BB1", "/data/tia", "0", "dotnet test"], Who = OwnerName,
        }, new ListFleet(_peer), Ct);
        handed.Ok.ShouldBeTrue(handed.Error);
        var id = handed.Made.ShouldNotBeNull();

        // The hand-over opens the peer's stream afresh: its snapshot no longer lists j10, so its history settles the row.
        await _peer.When(() => _peer.Open == 1 && _peer.Opened >= 2).WaitAsync(Ceiling, Ct);
        _peer.Snapshot(There(JobState.Running, step: "compiling"));
        await Told(id);

        (Row(id).State, Row(id).ExitCode).ShouldBe((JobState.Succeeded, 0));
        TextOf(_said.ShouldHaveSingleItem()).ShouldContain("the short one");
        // The first job is followed on the fresh stream as before.
        (Row().State, Row().EndedAt).ShouldBe((JobState.Running, null as DateTimeOffset?));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEndThatMeetsOneUnderWayIsLeftToItAndTakenOverWhenThatOneIsCut(bool cut)
    {
        // The stream a hand-over lets go is reading the last lines of an ended row while the fresh stream's snapshot ends that row again.
        _state.PutJob(Mirror());
        using var stopped = new CancellationTokenSource();
        var reading = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        static JobRow End(JobRow row) => RemoteJobs.Merge(row, There(JobState.Succeeded, exit: 0), Noon.AddMinutes(3));
        var first = _jobs.EndMirrorAsync("j7", End, _ => reading.Task, stopped.Token);
        var second = _jobs.EndMirrorAsync("j7", End, _ => Task.FromResult<string[]>(["read by the second"]), Ct);
        Row().EndedAt.ShouldBeNull();

        if (cut)
        {
            await stopped.CancelAsync();
        }
        reading.SetResult(["read by the first"]);
        if (cut)
        {
            await Should.ThrowAsync<OperationCanceledException>(() => first);
        }
        else
        {
            await first;
        }
        await second.WaitAsync(Ceiling, Ct);

        // Told once either way: an end that was cut is not the row's last chance.
        (Row().State, Row().Told).ShouldBe((JobState.Succeeded, true));
        TextOf(_said.ShouldHaveSingleItem()).ShouldContain(cut ? "read by the second" : "read by the first");
    }

    [Fact]
    public async Task ARestartedNodeFollowsALiveMirrorRowAgain()
    {
        // The store kept a running mirror row from before the restart; no hand-over signal comes.
        _state.PutJob(Mirror(state: JobState.Running) with { Step = "Passed 1 of 20" });
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        follow.Streams.ShouldBe(1);

        _peer.Lines = ["after the restart"];
        _peer.Snapshot(There(JobState.Succeeded, exit: 0));
        await Told();

        TextOf(_said.ShouldHaveSingleItem()).ShouldContain("after the restart");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APeerSilentPastTheRowsTimeoutEndsItFailedWithLostTouchAndTellsTheOwner(bool away)
    {
        _state.PutJob(Mirror(timeout: TimeSpan.FromMinutes(10)));
        _peer.Down = true;
        var follow = Follow(away ? _ => true : null);
        await follow.StartAsync(Ct);
        await Until(() => Row().Step is { } step && step.StartsWith("BB1 not answering since", StringComparison.Ordinal), "the row saying the peer is silent");
        _said.ShouldBeEmpty();

        // Just inside the timeout and the margin: still open.
        _clock.Advance(TimeSpan.FromMinutes(10) + RemoteJobs.LostMargin - TimeSpan.FromSeconds(5));
        await _clock.WhenWaiting(1);
        Row().EndedAt.ShouldBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        await Told();

        var lost = Row();
        (lost.State, lost.Error).ShouldBe((JobState.Failed, $"lost touch with BB1 since {Noon.ToLocalTime():HH:mm}"));
        var text = TextOf(_said.ShouldHaveSingleItem());
        text.ShouldContain("lost touch with BB1");
        text.ShouldContain("`pilot job j9 log --node BB1`");
        if (away)
        {
            _peer.Opened.ShouldBe(0);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AJobThePeerNoLongerListsIsLookedForInItsHistoryOnceThenEndedThereOrCalledLost(bool inHistory)
    {
        _state.PutJob(Mirror());
        if (inHistory)
        {
            _peer.History["j9"] = There(JobState.Failed, exit: 3, error: "exit 3");
        }
        _peer.Lines = ["found in history"];
        var follow = Follow();
        await StartedAndOpenAsync(follow);

        _peer.Snapshot(There(JobState.Running, id: "j2"));
        await Told();

        _peer.FindCalls.ShouldBe(1);
        var text = TextOf(_said.ShouldHaveSingleItem());
        if (inHistory)
        {
            (Row().State, Row().ExitCode).ShouldBe((JobState.Failed, 3));
            text.ShouldContain("exit 3");
            text.ShouldContain("found in history");
        }
        else
        {
            Row().State.ShouldBe(JobState.Failed);
            Row().Error.ShouldNotBeNull().ShouldContain("no longer on BB1");
            text.ShouldContain("no longer on BB1");
        }
    }

    [Fact]
    public async Task AStreamIsOpenOnlyWhileAMirrorRowIsOpenAndAHandOverOpensItAtOnce()
    {
        var follow = Follow();
        await follow.StartAsync(Ct);
        await _clock.WhenWaiting(1);
        _peer.Opened.ShouldBe(0);
        follow.Streams.ShouldBe(0);

        // The hand-over is the signal: no clock moves, and the stream opens.
        var handed = await _jobs.HandOverAsync(new CommandRequest
        {
            Verb = Verbs.Run, Target = Verbs.SessionTarget(OwnerId), Args = [Verbs.PeerArg, "BB1", "/data/tia", "0", "dotnet test"], Who = OwnerName,
        }, new ListFleet(_peer), Ct);
        handed.Ok.ShouldBeTrue(handed.Error);
        await _peer.When(() => _peer.Open == 1).WaitAsync(Ceiling, Ct);

        _peer.Snapshot(There(JobState.Succeeded, exit: 0));
        await Told(handed.Made.ShouldNotBeNull());

        // The row ended: nothing is open, and the stream is let go with no clock moved either.
        await _peer.When(() => _peer.Open == 0).WaitAsync(Ceiling, Ct);
        _peer.Opened.ShouldBe(1);
    }

    [Fact]
    public async Task ACancelOfAMirrorRowIsSentToThePeerAndSaysSoAndALeftOverRowIsLeftWithItsReason()
    {
        _state.PutJob(Mirror());

        var cancelled = await _jobs.CancelAsync(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget("j7"), Who = "controller" }, Ct);

        cancelled.Ok.ShouldBeTrue(cancelled.Error);
        cancelled.Way.ShouldNotBeNull().ShouldContain("BB1");
        cancelled.Way.ShouldContain("j9");
        _peer.Cancels.ShouldBe(["j9"]);
        // It ends when the peer says the job did, not on the word of the cancel.
        Row().State.ShouldBe(JobState.Running);

        _peer.CancelRefusal = "job j9 is not running";
        var refused = await _jobs.CancelAsync(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget("j7"), Who = "controller" }, Ct);
        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldNotBeNull().ShouldContain("BB1 refused");
        refused.Error.ShouldContain("job j9 is not running");

        _peer.CancelRefusal = null;
        _peer.CancelThrows = new HttpRequestException("connection refused");
        var unreachable = await _jobs.CancelAsync(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget("j7"), Who = "controller" }, Ct);
        unreachable.Ok.ShouldBeFalse();
        unreachable.Error.ShouldNotBeNull().ShouldContain("BB1 did not answer");
        Row().State.ShouldBe(JobState.Running);
    }

    [Fact]
    public async Task AnOwnersEndAndALandedFlightCancelTheirMirrorRowsJobsOnThePeerOnce()
    {
        _state.PutJob(Mirror("j7", "j9", JobState.Running));
        _state.PutJob(Mirror("j8", "j10", JobState.Queued));
        _state.PutJob(Mirror("j6", "j5", JobState.Succeeded) with { EndedAt = Noon });

        // The owner ended: its open mirror rows' jobs are cancelled on the peer, and the ended one is not.
        _jobs.CancelOwnedBy([OwnerId], "the owner ended").ShouldBe(2);
        await _jobs.MirrorCancelsSent();
        _peer.Cancels.OrderBy(c => c).ShouldBe(["j10", "j9"]);

        // Landed after that: nothing is sent twice.
        _jobs.CancelFor("TIA1", [OwnerId], "the flight landed").ShouldBe(0);
        _jobs.CancelRunningFor("TIA1", "the flight landed").ShouldBe(0);
        await _jobs.MirrorCancelsSent();
        _peer.Cancels.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ALandedFlightsRunningMirrorJobIsCancelledOnThePeerAndAQueuedOneIsDropped()
    {
        _state.PutJob(Mirror("j7", "j9", JobState.Running));
        _state.PutJob(Mirror("j8", "j10", JobState.Queued) with { Flight = "OTHER1" });

        _jobs.CancelRunningFor("TIA1", "the flight landed").ShouldBe(1);
        await _jobs.MirrorCancelsSent();
        _peer.Cancels.ShouldBe(["j9"]);

        _jobs.DropQueuedOf([OwnerId], "the owner's session ended").ShouldBe(1);
        await _jobs.MirrorCancelsSent();
        _peer.Cancels.OrderBy(c => c).ShouldBe(["j10", "j9"]);
    }

    [Fact]
    public async Task ACancelThatCannotReachThePeerLeavesTheRowAndIsTriedAgainByTheNextEnd()
    {
        _state.PutJob(Mirror());
        _peer.CancelThrows = new HttpRequestException("connection refused");

        _jobs.CancelOwnedBy([OwnerId], "the owner ended").ShouldBe(1);
        await _jobs.MirrorCancelsSent();
        Row().State.ShouldBe(JobState.Running);
        _peer.Cancels.ShouldBe(["j9"]);

        _peer.CancelThrows = null;
        _jobs.CancelOwnedBy([OwnerId], "the owner ended").ShouldBe(1);
        await _jobs.MirrorCancelsSent();
        _peer.Cancels.ShouldBe(["j9", "j9"]);
    }

    [Fact]
    public async Task ADroppedStreamIsOpenedAfterTheLastEventAppliedAndAnEndThatCameWhileItWasDownTellsTheOwnerOnce()
    {
        _state.PutJob(Mirror());
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5, There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");
        _peer.PushAt(8, There(JobState.Running, step: "Passed 5 of 20"));
        await Until(() => Row().Step == "Passed 5 of 20", "the later step");

        // The drop, and one try that does not reach the peer: neither moves the position.
        _peer.Down = true;
        _peer.Drop();
        await _clock.WhenWaiting(2).WaitAsync(Ceiling, Ct);
        _clock.Advance(follow.Backoff);
        await _peer.When(() => _peer.Opened == 2).WaitAsync(Ceiling, Ct);
        await _clock.WhenWaiting(2).WaitAsync(Ceiling, Ct);
        _peer.Down = false;
        _clock.Advance(follow.Backoff * 2);
        await _peer.When(() => _peer.Opened == 3 && _peer.Open == 1).WaitAsync(Ceiling, Ct);
        _peer.Positions.ShouldBe([null, FakePeer.At(8), FakePeer.At(8)]);

        // No snapshot: the end comes as a change since.
        _peer.Lines = ["end came while down"];
        _peer.PushAt(9, There(JobState.Succeeded, exit: 0));
        await Told();

        Row().State.ShouldBe(JobState.Succeeded);
        TextOf(_said.ShouldHaveSingleItem()).ShouldContain("end came while down");
    }

    [Theory]
    [InlineData("reset", true)]
    [InlineData("refused", true)]
    [InlineData("late", true)]
    [InlineData("socket", true)]
    [InlineData("closed", true)]
    [InlineData("skipped", false)]
    [InlineData("unreadable", false)]
    public async Task ThePositionIsKeptOnlyOverALostConnectionOrAClosedStream(string ending, bool kept)
    {
        _state.PutJob(Mirror());
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5, There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");

        await ReopenAsync(follow, ending switch
        {
            "reset" => new IOException("connection reset"),
            "refused" => new HttpRequestException("connection refused"),
            "late" => new TimeoutException("no answer"),
            "socket" => new System.Net.WebSockets.WebSocketException("aborted"),
            "skipped" => new InvalidDataException("out of order"),
            "unreadable" => new System.Text.Json.JsonException("not a message"),
            _ => null,
        });

        _peer.Positions.ShouldBe([null, kept ? FakePeer.At(5) : null]);
    }

    [Fact]
    public async Task RowsWhoseApplyThrewLeaveNoPositionSoTheNextOpenTakesASnapshot()
    {
        _state.PutJob(Mirror());
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5, There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");

        // A snapshot without the job, whose history read throws what no read is excused for.
        _peer.FindThrows = new InvalidOperationException("a row that does not read");
        _peer.SnapshotAt(9);
        await _clock.WhenWaiting(2).WaitAsync(Ceiling, Ct);
        _clock.Advance(follow.Backoff);
        await _peer.When(() => _peer.Opened == 2 && _peer.Open == 1).WaitAsync(Ceiling, Ct);

        _peer.Positions.ShouldBe([null, null]);
    }

    [Theory]
    [InlineData("handed over")]
    [InlineData("paired anew")]
    [InlineData("back from away")]
    public async Task AStreamOfANewRunIsOpenedWithNoPosition(string how)
    {
        _state.PutJob(Mirror());
        var away = false;
        var follow = Follow(_ => Volatile.Read(ref away));
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5, There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");

        switch (how)
        {
            case "handed over":
                follow.HandedOver("BB1");
                break;
            case "paired anew":
                _peer.HeldAs = "a-pairing";
                await follow.LookAsync(Ct);
                break;
            default:
                Volatile.Write(ref away, true);
                await follow.LookAsync(Ct);
                await _peer.When(() => _peer.Open == 0).WaitAsync(Ceiling, Ct);
                Volatile.Write(ref away, false);
                await follow.LookAsync(Ct);
                break;
        }
        await _peer.When(() => _peer.Opened == 2 && _peer.Open == 1).WaitAsync(Ceiling, Ct);

        _peer.Positions.ShouldBe([null, null]);
    }

    [Fact]
    public async Task APeerHeardAgainAfterADropGivesTheRowItsStepFromBeforeTheSilenceWithNoNewRowOfTheJob()
    {
        _state.PutJob(Mirror());
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5, There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");

        await ReopenAsync(follow, new IOException("connection reset"));
        // The open alone hears nobody.
        await Until(() => Row().Step == Silent(Noon), "the row saying the peer is silent");
        _peer.PushAt(6);

        await Until(() => Row().Step == "compiling", "the step from before the silence");
        Row().State.ShouldBe(JobState.Running);
    }

    [Fact]
    public async Task ARowStoredSilentWithNoStepKeptSaysTheHandOverOnceThePeerIsHeard()
    {
        _state.PutJob(Mirror() with { Step = "BB1 not answering since 09:00" });
        _peer.Down = true;
        var follow = Follow();
        await follow.StartAsync(Ct);
        await Until(() => Row().Step == Silent(Noon), "the row saying the peer is silent");
        await _clock.WhenWaiting(2).WaitAsync(Ceiling, Ct);

        _peer.Down = false;
        _clock.Advance(follow.Backoff);
        await _peer.When(() => _peer.Open == 1).WaitAsync(Ceiling, Ct);
        _peer.PushAt(6);

        await Until(() => Row().Step == "handed to BB1, which runs it as j9", "the hand-over step");
    }

    [Fact]
    public async Task AHistoryReadThatFailedIsAskedAgainWhileTheStreamStaysUp()
    {
        _state.PutJob(Mirror());
        _peer.FindThrows = new HttpRequestException("connection refused");
        _peer.History["j9"] = There(JobState.Failed, exit: 3, error: "exit 3");
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5);

        // The rescan's timer and the asking's; a read that fails again is asked once more.
        foreach (var call in Enumerable.Range(1, 2))
        {
            await _peer.When(() => _peer.FindCalls == call).WaitAsync(Ceiling, Ct);
            await _clock.WhenWaiting(2).WaitAsync(Ceiling, Ct);
            Row().EndedAt.ShouldBeNull();
            if (call == 2)
            {
                _peer.FindThrows = null;
            }
            _clock.Advance(follow.Rescan);
        }
        await Told();

        (Row().State, Row().ExitCode).ShouldBe((JobState.Failed, 3));
        _said.Count.ShouldBe(1);
        (_peer.FindCalls, _peer.Opened).ShouldBe((3, 1));
    }

    [Fact]
    public async Task AHistoryReadThatKeepsFailingIsAskedLessAndLessOften()
    {
        _state.PutJob(Mirror());
        _peer.FindThrows = new HttpRequestException("connection refused");
        var follow = Follow(maxBackoff: TimeSpan.FromMinutes(1));
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5);

        // The waits before the second, third and fourth read, counted in rescans: one, then doubled, then held at the longest.
        var calls = 1;
        foreach (var rescans in new[] { 1, 2, 2 })
        {
            await _peer.When(() => _peer.FindCalls == calls).WaitAsync(Ceiling, Ct);
            for (var passed = 1; passed <= rescans; passed++)
            {
                // The rescan's timer and the asking's.
                await _clock.WhenWaiting(2).WaitAsync(Ceiling, Ct);
                _peer.FindCalls.ShouldBe(calls);
                _clock.Advance(follow.Rescan);
            }
            calls++;
        }
        await _peer.When(() => _peer.FindCalls == calls).WaitAsync(Ceiling, Ct);
    }

    [Fact]
    public async Task AStreamThatNeverSendsItsSnapshotEndsTheRowWithLostTouch()
    {
        _state.PutJob(Mirror(timeout: TimeSpan.FromMinutes(10)));
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        await _clock.WhenWaiting(1).WaitAsync(Ceiling, Ct);

        _clock.Advance(TimeSpan.FromMinutes(11) + RemoteJobs.LostMargin);
        await Told();

        Row().Error.ShouldBe($"lost touch with BB1 since {Noon.ToLocalTime():HH:mm}");
    }

    [Theory]
    [InlineData(JobState.Running)]
    [InlineData(JobState.Succeeded)]
    public async Task ARowThePeerNamesAfterASilenceKeepsNoStepFromBeforeIt(JobState state)
    {
        _state.PutJob(Mirror());
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5, There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");
        await ReopenAsync(follow, new IOException("connection reset"));
        await Until(() => Row().Step == Silent(Noon), "the row saying the peer is silent");
        follow.StepsKept.ShouldBe(1);

        _peer.PushAt(6, There(state, step: "testing"));

        await Until(() => follow.StepsKept == 0 && Row().Step == "testing", "the peer's step, with none kept");
    }

    [Fact]
    public async Task APeerThatTakesTheConnectionAndSaysNothingEndsTheRowWithLostTouch()
    {
        _state.PutJob(Mirror(timeout: TimeSpan.FromMinutes(10)));
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5, There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");

        await ReopenAsync(follow, new TimeoutException("no pong"));
        await Until(() => Row().Step == Silent(Noon), "the row saying the peer is silent");
        _clock.Advance(TimeSpan.FromMinutes(11) + RemoteJobs.LostMargin);
        await Told();

        Row().Error.ShouldBe($"lost touch with BB1 since {Noon.ToLocalTime():HH:mm}");
    }

    [Fact]
    public async Task AStreamThatWasUpAndQuietLongerThanTheTimeoutDoesNotLoseTheRowWhenItDrops()
    {
        _state.PutJob(Mirror(timeout: TimeSpan.FromMinutes(10)));
        var follow = Follow();
        await StartedAndOpenAsync(follow);
        _peer.SnapshotAt(5, There(JobState.Running, step: "compiling"));
        await Until(() => Row().Step == "compiling", "the running step");

        _clock.Advance(TimeSpan.FromHours(1));
        _peer.Down = true;
        _peer.Drop();

        await Until(() => Row().Step == Silent(Noon.AddHours(1)), "the row silent since the drop");
        Row().EndedAt.ShouldBeNull();
    }
}
