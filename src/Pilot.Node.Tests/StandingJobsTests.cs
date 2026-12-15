using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The standing jobs (#1858): a text the node says to the watchtower every so often, skipped when nothing changed. All on a clock a test
/// moves, in memory, with a fake say: no real process and no wait.
/// </summary>
public sealed class StandingJobsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-standing-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new(Start);
    private string _state = "a";

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    private StandingJobs Jobs() => new(StandingJobs.FileIn(_data), _time) { Fingerprint = () => _state };

    private static string Added(StandingJobs jobs, string every = "1h", string text = "sweep the flights")
    {
        var (id, error) = jobs.Add(every, text, "gui");
        error.ShouldBeNull();
        return id.ShouldNotBeNull();
    }

    [Fact]
    public void ARunFiresAtItsNextRunAndIsSaidOnce()
    {
        var jobs = Jobs();
        Added(jobs).ShouldBe("sj1");

        _time.Advance(TimeSpan.FromMinutes(59));
        jobs.Look();
        jobs.Pending.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(1));
        jobs.Look();
        jobs.Look();
        var run = jobs.Pending.ShouldHaveSingleItem();
        (run.JobId, run.Text).ShouldBe(("sj1", "sweep the flights"));

        jobs.Said([run]);
        jobs.Pending.ShouldBeEmpty();
        jobs.Look();
        jobs.Pending.ShouldBeEmpty();
        var job = jobs.Standing().Single();
        (job.LastAt, job.LastFingerprint, job.LastOutcome).ShouldBe((_time.GetUtcNow(), "a", StandingJobs.SaidOutcome));
        job.NextAt.ShouldBe(Start.AddHours(2));
    }

    [Fact]
    public void ARunIsSkippedWhenNothingChangedSinceTheLastSaidRunAndFiresAgainOnceSomethingDoes()
    {
        var jobs = Jobs();
        Added(jobs);
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();
        jobs.Said(jobs.Pending);

        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();
        jobs.Pending.ShouldBeEmpty();
        jobs.Standing().Single().LastOutcome.ShouldBe(StandingJobs.SkippedOutcome);

        _state = "b";
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();
        jobs.Pending.ShouldHaveSingleItem();
    }

    [Fact]
    public void AnUnsaidRunKeepsNothingAndAFirstRunWithNoHistoryIsSaid()
    {
        var jobs = Jobs();
        Added(jobs);
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();

        // Not said: the last said fingerprint is still none, so the next due run is not skipped as unchanged.
        jobs.Standing().Single().LastFingerprint.ShouldBeNull();
        jobs.Pending.Count.ShouldBe(1);
    }

    [Fact]
    public void ARestartedNodeKeepsEachJobItsIdItsNextRunAndItsLastSaidFingerprint()
    {
        var first = Jobs();
        Added(first, "30m", "one");
        Added(first, "2h", "two");
        _time.Advance(TimeSpan.FromMinutes(30));
        first.Look();
        first.Said(first.Pending);

        var restarted = Jobs();
        restarted.Standing().Select(j => (j.Id, j.Every, j.Text, j.NextAt, j.LastFingerprint)).ShouldBe(
        [
            ("sj1", TimeSpan.FromMinutes(30), "one", Start.AddHours(1), "a"),
            ("sj2", TimeSpan.FromHours(2), "two", Start.AddHours(2), null),
        ]);
        // Unchanged since the last said run: skipped, as it would have been without the restart.
        _time.Advance(TimeSpan.FromMinutes(30));
        restarted.Look();
        restarted.Pending.ShouldBeEmpty();
        // The next id goes on from the file.
        Added(restarted).ShouldBe("sj3");
    }

    [Fact]
    public void RunsMissedWhileTheNodeWasDownFireOnceNotOnceEach()
    {
        var first = Jobs();
        Added(first, "10m");

        // Six hours later a node starts over the same folder: 36 runs were missed.
        _time.Advance(TimeSpan.FromHours(6));
        var restarted = Jobs();
        restarted.Look();

        restarted.Pending.ShouldHaveSingleItem();
        restarted.Look();
        restarted.Pending.Count.ShouldBe(1);
        // The next run is on the job's own grid, not drifted to the restart.
        restarted.Standing().Single().NextAt.ShouldBe(Start.AddHours(6).AddMinutes(10));
    }

    [Fact]
    public void ARunDueWhileTheLastIsStillUnsaidWaitsAndIsNeverQueuedTwice()
    {
        var jobs = Jobs();
        Added(jobs, "10m");
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            jobs.Look();
        }

        var waiting = jobs.Pending.ShouldHaveSingleItem();
        _state = "b";
        _time.Advance(TimeSpan.FromMinutes(10));
        jobs.Look();
        // Still the one run, now carrying what the node holds now, so what is said last is what is marked said.
        var latest = jobs.Pending.ShouldHaveSingleItem();
        latest.Key.ShouldBe(waiting.Key);
        latest.Fingerprint.ShouldBe("b");
        jobs.Said([latest]);
        jobs.Standing().Single().LastFingerprint.ShouldBe("b");
    }

    [Fact]
    public void AStoppedJobNeverFiresAgainAndItsIdIsNotReused()
    {
        var jobs = Jobs();
        Added(jobs, "10m");
        _time.Advance(TimeSpan.FromMinutes(10));
        jobs.Look();
        jobs.Pending.ShouldHaveSingleItem();

        jobs.Stop("sj1").Id.ShouldBe("sj1");
        jobs.Pending.ShouldBeEmpty();
        _time.Advance(TimeSpan.FromHours(3));
        jobs.Look();
        jobs.Pending.ShouldBeEmpty();
        jobs.Standing().ShouldBeEmpty();
        jobs.Lines().ShouldBeEmpty();
        jobs.Stop("sj1").Error.ShouldNotBeNull().ShouldContain("sj1");
        jobs.Stop("").Error.ShouldNotBeNull();

        Added(jobs).ShouldBe("sj2");
        // Nor after a restart.
        Jobs().Standing().Select(j => j.Id).ShouldBe(["sj2"]);
        Added(Jobs()).ShouldBe("sj3");
    }

    [Theory]
    [InlineData("5m", "10 minutes to 7 days")]
    [InlineData("9m", "10 minutes to 7 days")]
    [InlineData("8d", "10 minutes to 7 days")]
    [InlineData("soon", "10 minutes to 7 days")]
    public void AnIntervalOutsideTenMinutesToSevenDaysIsRefusedWithTheBounds(string every, string reason)
    {
        var jobs = Jobs();
        jobs.Add(every, "sweep", "gui").Error.ShouldNotBeNull().ShouldContain(reason);
        jobs.Standing().ShouldBeEmpty();
        // The bounds themselves are fine.
        jobs.Add("10m", "sweep", "gui").Error.ShouldBeNull();
        jobs.Add("7d", "sweep", "gui").Error.ShouldBeNull();
    }

    [Fact]
    public void AnEmptyTextANodeWithNoWatchtowerAndAFlightsOwnSessionAreEachRefusedWithTheReason()
    {
        var jobs = Jobs();
        jobs.Add("1h", "   ", "gui").Error.ShouldNotBeNull().ShouldContain("text");

        jobs.Enabled = () => false;
        jobs.Add("1h", "sweep", "gui").Error.ShouldNotBeNull().ShouldContain("--no-watchtower");
        jobs.Standing().ShouldBeEmpty();

        var state = new NodeState(new InMemoryJournal(), _time);
        var schedule = new CommandRequest { Verb = Verbs.Schedule, Target = Verbs.NodeTarget, Args = ["1h", "sweep"], Who = "du1-tia9-parser" };
        var stop = schedule with { Verb = Verbs.ScheduleStop, Args = ["sj1"] };
        var flight = new Standing(StandingKind.FlightSession, "TIA9");
        flight.Refusal(schedule, state).ShouldNotBeNull().ShouldContain("flight session");
        flight.Refusal(stop, state).ShouldNotBeNull().ShouldContain("flight session");
        new Standing(StandingKind.Investigator).Refusal(schedule, state).ShouldNotBeNull();
        Standing.Person.Refusal(schedule, state).ShouldBeNull();
        new Standing(StandingKind.Lookout).Refusal(schedule, state).ShouldBeNull();
        new Standing(StandingKind.Assistant).Refusal(stop, state).ShouldBeNull();
    }

    [Fact]
    public void TheFingerprintMovesWithWhatThePersonWouldCareAboutAndNotWithWhatMovesByItself()
    {
        var state = new NodeState(new InMemoryJournal(), _time);
        state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
        var before = StandingJobs.FingerprintOf(state);

        // Time, a session's row and a Handled line move by themselves: no news.
        _time.Advance(TimeSpan.FromHours(5));
        state.RaiseCard(CardBin.Handled, "worker-nudged", "flight/TIA9/parser", "nudged");
        state.PutSession(new SessionRow { Id = "job1", SessionId = "job1-0000", Name = "du1-tia9-parser", Role = SessionRole.Worker, Kind = SessionKind.Background, Cwd = "/r", State = SessionState.Working, ContextTokens = 5, ContextWindow = 200_000, SpendWeighted = 123, StartedAt = Start });
        StandingJobs.FingerprintOf(state).ShouldBe(before);

        // A card to answer, and a leg's state, are news.
        state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA9/parser", "TIA9/parser failed");
        var withCard = StandingJobs.FingerprintOf(state);
        withCard.ShouldNotBe(before);
        state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
        StandingJobs.FingerprintOf(state).ShouldNotBe(withCard);
    }

    [Fact]
    public void TheLastOutcomeIsRecordedFromTheRunsEndAndSurvivesARestart()
    {
        var jobs = Jobs();
        var id = Added(jobs);
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();
        jobs.Said(jobs.Pending);

        jobs.Ended([id], quiet: true);
        jobs.Standing().Single().LastOutcome.ShouldBe(StandingJobs.NothingNewOutcome);
        Jobs().Standing().Single().LastOutcome.ShouldBe("nothing new");

        _state = "b";
        _time.Advance(TimeSpan.FromHours(1));
        jobs.Look();
        jobs.Said(jobs.Pending);
        jobs.Ended([id, "sj9"], quiet: false);
        jobs.Standing().Single().LastOutcome.ShouldBe(StandingJobs.ReportedOutcome);
    }

    [Fact]
    public void AStoppedJobKeepsItsOutcomeWhenItsTurnEndsAfterward()
    {
        var jobs = Jobs();
        var id = Added(jobs);
        jobs.Stop(id);
        jobs.Ended([id], quiet: true);
        jobs.Standing().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("<nothing-new/>", true)]
    [InlineData("Checked.\n<nothing-new/>\n", true)]
    [InlineData("TIA9 needs you.", false)]
    [InlineData("<nothing-new/> but TIA9 needs you.", false)]
    public void ATurnIsQuietWhenItsWordsEndOnTheMarker(string words, bool quiet) =>
        StandingJobs.EndsQuiet(words).ShouldBe(quiet);

    [Fact]
    public void AJobIsReadBackFromARunsMessage()
    {
        StandingJobs.JobOf(StandingJobs.RunMessage("sj12", TimeSpan.FromHours(1), "sweep")).ShouldBe("sj12");
        StandingJobs.JobOf("sweep the flights").ShouldBeNull();
        StandingJobs.JobOf("[standing job , every 1h] x").ShouldBeNull();
    }

    /// <summary>The watchtower side: a due run is said once, in the node's voice, when it is not on a turn.</summary>
    public sealed class SayingTests : IDisposable
    {
        private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-standing-say-" + Guid.NewGuid().ToString("N"));
        private readonly ManualTime _time = new(Start);
        private readonly NodeState _state;
        private readonly FakeWorkers _workers = new();
        private readonly List<CommandRequest> _said = [];
        private readonly StandingJobs _jobs;
        private readonly Watchtower _tower;

        public SayingTests()
        {
            var options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
            _state = new NodeState(new InMemoryJournal(), _time);
            _jobs = new StandingJobs(StandingJobs.FileIn(_data), _time) { Fingerprint = () => "a" };
            _tower = new Watchtower(_state, _workers, Run, options, _time) { Pilot = "pilot", Schedules = _jobs };
            _state.PutFlight(new FlightRow
            {
                Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
                State = FlightState.Flying, CreatedAt = Start,
            });
        }

        public void Dispose()
        {
            if (Directory.Exists(_data))
            {
                TestDirs.DeleteTree(_data);
            }
        }

        private Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken)
        {
            _said.Add(command);
            return Task.FromResult(_state.Complete(command, null));
        }

        private void Row(SessionState state) =>
            _state.PutSession(new SessionRow
            {
                Id = "job00001", SessionId = "job00001-0000-4000-8000-000000000000", Name = "du1-watchtower", Kind = SessionKind.Background, Cwd = "/w",
                Role = SessionRole.Watchtower, ContextTokens = 10_000, ContextWindow = 200_000, State = state, SpendWeighted = 0, LastResponseAt = _time.GetUtcNow(), StartedAt = Start,
            });

        [Fact]
        public async Task ADueRunWaitsOutATurnAndIsThenSaidOnceInTheNodesVoiceNamingTheJob()
        {
            await _tower.LookAsync(Ct);
            Row(SessionState.Working);
            _jobs.Add("1h", "sweep the flights", "gui").Id.ShouldBe("sj1");
            _time.Advance(TimeSpan.FromHours(1));
            _jobs.Look();

            await _tower.LookAsync(Ct);
            _said.ShouldBeEmpty();
            _jobs.Pending.ShouldHaveSingleItem();

            Row(SessionState.Idle);
            await _tower.LookAsync(Ct);
            await _tower.LookAsync(Ct);

            var say = _said.ShouldHaveSingleItem();
            (say.Verb, say.Target, say.Who).ShouldBe((Verbs.Say, "session/job00001", "node"));
            say.Args[0].ShouldBe($"[standing job sj1, every 1h] sweep the flights\n{StandingJobs.QuietRule}");
            _jobs.Pending.ShouldBeEmpty();
            _jobs.Standing().Single().LastOutcome.ShouldBe(StandingJobs.SaidOutcome);
        }

        [Fact]
        public async Task ASayThatFailsLeavesTheRunPendingAndNotMarkedSaid()
        {
            var tower = new Watchtower(_state, _workers, (c, _) => Task.FromResult(_state.Complete(c, "the intercom did not deliver it")), new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1"), _time)
            {
                Pilot = "pilot", Schedules = _jobs,
            };
            await tower.LookAsync(Ct);
            Row(SessionState.Idle);
            _jobs.Add("1h", "sweep", "gui");
            _time.Advance(TimeSpan.FromHours(1));
            _jobs.Look();

            await tower.LookAsync(Ct);

            _jobs.Pending.ShouldHaveSingleItem();
            _jobs.Standing().Single().LastFingerprint.ShouldBeNull();
        }

        [Fact]
        public void ADueRunKeepsTheWatchtowerLiveButAJobBetweenRunsDoesNot()
        {
            _state.PutFlight(_state.Flights().Single() with { State = FlightState.Landed, LandedAt = Start });
            _tower.Watching().ShouldBeNull();

            _jobs.Add("1h", "sweep", "gui");
            _tower.Watching().ShouldBeNull();

            _time.Advance(TimeSpan.FromHours(1));
            _jobs.Look();
            _tower.Watching().ShouldNotBeNull().ShouldContain("standing job sj1");
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;
    }
}
