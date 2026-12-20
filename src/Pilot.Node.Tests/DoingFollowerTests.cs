using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The doing line follows the flights that are worked on (pilot #1854). Every test runs the follower one look at a time
/// (<see cref="DoingFollower.StepAsync"/>) on a clock the test moves, against a fake model, so nothing waits and nothing runs <c>claude</c>.
/// </summary>
public sealed class DoingFollowerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A model that can be held, or made to fail, and says how many calls are in it at once.</summary>
    private sealed class GatedModel : IDoingModel
    {
        public string Model => "haiku";

        public int Calls { get; private set; }

        public int InFlight { get; private set; }

        public int MostInFlight { get; private set; }

        public Exception? Fails { get; set; }

        public TaskCompletionSource? Gate { get; set; }

        public async Task<SummaryAnswer> AskAsync(string prompt, CancellationToken cancellationToken)
        {
            Calls++;
            InFlight++;
            MostInFlight = Math.Max(MostInFlight, InFlight);
            try
            {
                if (Gate is { } gate)
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }
                return Fails is { } failure ? throw failure : new SummaryAnswer("Writing the follower tests", 1000, null) { Usage = new MessageUsage(10, 200, 300, 490) };
            }
            finally
            {
                InFlight--;
            }
        }
    }

    private sealed class ListSink : INodeEventSink
    {
        public int Capacity => 1000;

        public bool TryWrite(byte[] message) => true;

        public void Overflowed()
        {
        }
    }

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly GatedModel _model = new();
    private readonly DoingLines _lines;
    private readonly DoingFollower _follower;
    private readonly SpendLedger _ledger;
    private List<TranscriptEntry> _talk = [Say(0, "Reading the code")];
    private int _perHour = 20;
    private bool _held;

    public DoingFollowerTests()
    {
        _ledger = new SpendLedger(null, _time);
        _state = new NodeState(new InMemoryJournal(), _time);
        _lines = new DoingLines(_state, _model, _time, _ledger, _ => _talk);
        _follower = new DoingFollower(_state, _lines, _time) { PerHour = () => _perHour, Held = () => _held };
    }

    private static TranscriptEntry Say(int i, string text) => new() { Index = i, Kind = TranscriptKind.Assistant, Text = text };

    private IDisposable Attach() => _state.Subscribe(null, null, new ListSink());

    private void Fly(string code, bool session = true)
    {
        _state.PutFlight(new FlightRow
        {
            Code = code, Repo = "pilot", RepoPath = "/r", Issue = 1, Title = "Show a summary", Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"/r/w/{code}",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = Start,
        });
        Leg(code, tick: false);
        if (session)
        {
            Work(code, SessionState.Working);
        }
    }

    private void Leg(string code, bool tick) => _state.PutLeg(new LegRow
    {
        Flight = code, Name = "doing-follow", Order = 1, Goal = "Follow", DoneWhen = "Tests pass", State = LegState.Flying,
        Checklist = [new CheckItem { Text = "Read the code", Done = true }, new CheckItem { Text = "Write the tests", Done = tick }],
    });

    // A flight with no leg flying: only its reviewer works on it.
    private void Review(string code)
    {
        Fly(code, session: false);
        _state.PutLeg(new LegRow { Flight = code, Name = "doing-follow", Order = 1, Goal = "Follow", DoneWhen = "x", State = LegState.Done });
        Work(code, SessionState.Working, SessionRole.Reviewer);
    }

    private void Job(string owner, JobState state) => _state.PutJob(new JobRow
    {
        Id = "j1", Command = "dotnet test", Cwd = "/r", Owner = owner, State = state, LogPath = "/l/j1", Timeout = TimeSpan.FromHours(1), StartedAt = Start,
    });

    private void Work(string code, SessionState state, SessionRole role = SessionRole.Worker) => _state.PutSession(new SessionRow
    {
        Id = $"s-{code}", SessionId = $"s-{code}-0000", Name = $"se1-{code}-w", Kind = SessionKind.Background, Cwd = "/r", Role = role, Flight = code,
        ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = Start,
    });

    private async Task AfterAsync(TimeSpan by)
    {
        _time.Advance(by);
        await _follower.StepAsync(Ct);
    }

    private FlightDoing? Doing(string code) => _state.Flights().First(f => f.Code == code).Doing;

    [Fact]
    public async Task NoClientAttachedAsksNothing()
    {
        Fly("PIL1");
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromMinutes(10));
        await AfterAsync(TimeSpan.FromMinutes(10));
        _model.Calls.ShouldBe(0);
        Doing("PIL1").ShouldBeNull();
    }

    [Fact]
    public async Task AChangeOfStepIsAskedForAfter30SecondsOfQuiet()
    {
        using var client = Attach();
        Fly("PIL1");
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromSeconds(29));
        _model.Calls.ShouldBe(0);
        await AfterAsync(TimeSpan.FromSeconds(2));
        _model.Calls.ShouldBe(1);
        Doing("PIL1").ShouldNotBeNull().Text.ShouldBe("Writing the follower tests");
    }

    [Fact]
    public async Task StepsThatKeepChangingKeepTheQuietSpellOpen()
    {
        using var client = Attach();
        Fly("PIL1");
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromSeconds(20));
        Leg("PIL1", tick: true);
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromSeconds(20));
        _model.Calls.ShouldBe(0);
        await AfterAsync(TimeSpan.FromSeconds(11));
        _model.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task AStepChangeIsAskedForAtMostOncePer5MinutesPerFlight()
    {
        using var client = Attach();
        Fly("PIL1");
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromSeconds(31));
        _model.Calls.ShouldBe(1);

        Leg("PIL1", tick: true);
        await AfterAsync(TimeSpan.FromSeconds(5));
        await AfterAsync(TimeSpan.FromSeconds(60));
        await AfterAsync(TimeSpan.FromMinutes(3));
        _model.Calls.ShouldBe(1);
        await AfterAsync(TimeSpan.FromMinutes(1));
        _model.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task AChangeOfTranscriptAloneIsAskedForAtMostOncePer15Minutes()
    {
        using var client = Attach();
        Fly("PIL1");
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromSeconds(31));
        _model.Calls.ShouldBe(1);

        _talk = [Say(0, "Reading the code"), Say(1, "Writing the follower")];
        await AfterAsync(TimeSpan.FromMinutes(6));
        await AfterAsync(TimeSpan.FromMinutes(8));
        _model.Calls.ShouldBe(1);
        await AfterAsync(TimeSpan.FromMinutes(2));
        _model.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task AFlightWhoseKeptFingerprintsMatchIsNotAskedAgainEvenAfterARestart()
    {
        using var client = Attach();
        Fly("PIL1");
        (await _lines.MakeAsync("PIL1", Ct)).Error.ShouldBeNull();
        _model.Calls.ShouldBe(1);

        // A node that restarted has a fresh follower over the same state: the kept row holds what the line was made from.
        var restarted = new DoingFollower(_state, _lines, _time) { PerHour = () => _perHour };
        await restarted.StepAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(40));
        await restarted.StepAsync(Ct);
        await restarted.StepAsync(Ct);
        _model.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task NeverMoreThanThePerHourCapInAnyHourAndTheOldestLineGoesFirst()
    {
        _perHour = 2;
        using var client = Attach();
        Fly("PIL3");
        Fly("PIL1");
        Fly("PIL2");
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromSeconds(31));
        await AfterAsync(TimeSpan.FromSeconds(5));
        await AfterAsync(TimeSpan.FromSeconds(5));
        await AfterAsync(TimeSpan.FromMinutes(20));
        // Two in the hour, whatever the gaps: those with no line yet, by code.
        _model.Calls.ShouldBe(2);
        Doing("PIL1").ShouldNotBeNull();
        Doing("PIL2").ShouldNotBeNull();
        Doing("PIL3").ShouldBeNull();

        await AfterAsync(TimeSpan.FromMinutes(40));
        Doing("PIL3").ShouldNotBeNull();
        _model.Calls.ShouldBe(3);
    }

    [Fact]
    public async Task ZeroIsOffAndTakesTheKeptLinesAway()
    {
        using var client = Attach();
        Fly("PIL1");
        (await _lines.MakeAsync("PIL1", Ct)).Error.ShouldBeNull();
        Doing("PIL1").ShouldNotBeNull();
        _perHour = 0;
        await AfterAsync(TimeSpan.FromMinutes(30));
        Doing("PIL1").ShouldBeNull();
        _model.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task NothingIsAskedDuringAUsageHold()
    {
        using var client = Attach();
        Fly("PIL1");
        _held = true;
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromMinutes(10));
        _model.Calls.ShouldBe(0);
        _held = false;
        await AfterAsync(TimeSpan.FromSeconds(5));
        await AfterAsync(TimeSpan.FromSeconds(31));
        _model.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task OneCallAtATime()
    {
        using var client = Attach();
        Fly("PIL1");
        Fly("PIL2");
        await _follower.StepAsync(Ct);
        _model.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _time.Advance(TimeSpan.FromSeconds(31));
        var first = _follower.StepAsync(Ct);
        await _follower.StepAsync(Ct);
        _model.Calls.ShouldBe(1);
        _model.Gate.SetResult();
        await first;
        _model.MostInFlight.ShouldBe(1);
    }

    [Fact]
    public async Task AFailedCallWaitsForItsGapAndIsNeverRetriedAtOnce()
    {
        using var client = Attach();
        Fly("PIL1");
        _model.Fails = new InvalidOperationException("claude exited 1");
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromSeconds(31));
        _model.Calls.ShouldBe(1);
        Doing("PIL1").ShouldBeNull();

        await AfterAsync(TimeSpan.FromSeconds(5));
        await AfterAsync(TimeSpan.FromMinutes(2));
        await AfterAsync(TimeSpan.FromMinutes(2));
        _model.Calls.ShouldBe(1);
        _model.Fails = null;
        await AfterAsync(TimeSpan.FromMinutes(1.5));
        _model.Calls.ShouldBe(2);
        Doing("PIL1").ShouldNotBeNull();
    }

    [Fact]
    public async Task ALookThatThrowsIsLoggedAndTheNextLookGoesOn()
    {
        using var client = Attach();
        Fly("PIL1");
        var log = new StringWriter();
        var follower = new DoingFollower(_state, _lines, _time) { PerHour = () => throw new InvalidOperationException("settings unreadable"), Error = log };
        await follower.LookAsync(Ct);
        log.ToString().ShouldContain("settings unreadable");
    }

    [Fact]
    public async Task TheLineOfAFlightWhoseWorkerEndedIsTakenOffWithNoCall()
    {
        using var client = Attach();
        Fly("PIL1");
        (await _lines.MakeAsync("PIL1", Ct)).Error.ShouldBeNull();
        _model.Calls.ShouldBe(1);

        Work("PIL1", SessionState.Ended);
        _state.PutLeg(new LegRow { Flight = "PIL1", Name = "doing-follow", Order = 1, Goal = "Follow", DoneWhen = "x", State = LegState.Done });
        await AfterAsync(TimeSpan.FromSeconds(5));
        Doing("PIL1").ShouldBeNull();
        await AfterAsync(TimeSpan.FromMinutes(30));
        _model.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task AReviewerThatGoesIdleAndWakesInsideTheGapIsNotAskedForAgain()
    {
        using var client = Attach();
        Review("PIL1");
        await _follower.StepAsync(Ct);
        await AfterAsync(TimeSpan.FromSeconds(31));
        _model.Calls.ShouldBe(1);

        Work("PIL1", SessionState.Idle, SessionRole.Reviewer);
        await AfterAsync(TimeSpan.FromSeconds(5));
        Doing("PIL1").ShouldBeNull();
        Work("PIL1", SessionState.Working, SessionRole.Reviewer);
        await AfterAsync(TimeSpan.FromSeconds(5));
        await AfterAsync(TimeSpan.FromSeconds(31));
        await AfterAsync(TimeSpan.FromMinutes(3));
        _model.Calls.ShouldBe(1);

        // The gap over, it is asked for: the line was taken off, so there is none to keep.
        await AfterAsync(TimeSpan.FromMinutes(2));
        _model.Calls.ShouldBe(2);
        Doing("PIL1").ShouldNotBeNull();
    }

    [Theory]
    [InlineData(JobState.Queued, true)]
    [InlineData(JobState.Running, true)]
    [InlineData(JobState.Succeeded, false)]
    public async Task AnIdleReviewerKeepsItsLineOnlyWhileAJobOfItsOwnIsToWakeIt(JobState job, bool kept)
    {
        using var client = Attach();
        Review("PIL1");
        (await _lines.MakeAsync("PIL1", Ct)).Error.ShouldBeNull();
        Work("PIL1", SessionState.Idle, SessionRole.Reviewer);
        Job("s-PIL1", job);
        await AfterAsync(TimeSpan.FromSeconds(5));
        (Doing("PIL1") is not null).ShouldBe(kept);

        Job("s-someone-else", job);
        await AfterAsync(TimeSpan.FromSeconds(5));
        Doing("PIL1").ShouldBeNull();
        _model.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task ARestartCountsTheHoursCallsFromTheLedgerAlsoOfLinesSinceTakenOff()
    {
        _perHour = 2;
        using var client = Attach();
        Review("PIL1");
        (await _lines.MakeAsync("PIL1", Ct)).Error.ShouldBeNull();
        _time.Advance(TimeSpan.FromMinutes(6));
        (await _lines.MakeAsync("PIL1", Ct)).Error.ShouldBeNull();
        _state.UpdateFlight("PIL1", f => f with { Doing = null });

        var restarted = new DoingFollower(_state, _lines, _time) { PerHour = () => _perHour };
        await restarted.StepAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(20));
        await restarted.StepAsync(Ct);
        await restarted.StepAsync(Ct);
        _model.Calls.ShouldBe(2);

        // The first of the two leaves the hour.
        _time.Advance(TimeSpan.FromMinutes(35));
        await restarted.StepAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(31));
        await restarted.StepAsync(Ct);
        _model.Calls.ShouldBe(3);
    }

    [Fact]
    public async Task AHeldLandedOrFlightWithNothingWorkingOnItHasNoLine()
    {
        using var client = Attach();
        Fly("PIL1");
        Fly("PIL2");
        Fly("PIL3", session: false);
        _state.PutLeg(new LegRow { Flight = "PIL3", Name = "doing-follow", Order = 1, Goal = "Follow", DoneWhen = "x", State = LegState.Planned });
        foreach (var code in new[] { "PIL1", "PIL2", "PIL3" })
        {
            (await _lines.MakeAsync(code, Ct)).Error.ShouldBeNull();
        }
        _state.UpdateFlight("PIL1", f => f with { OnHold = new FlightOnHold { Reason = "wait", Since = Start, By = "owner" } });
        _state.UpdateFlight("PIL2", f => f with { State = FlightState.Landed });
        await AfterAsync(TimeSpan.FromSeconds(5));
        Doing("PIL1").ShouldBeNull();
        Doing("PIL2").ShouldBeNull();
        Doing("PIL3").ShouldBeNull();
        _model.Calls.ShouldBe(3);
    }
}
