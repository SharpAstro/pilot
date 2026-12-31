using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The leg watch: no flying leg's worker stalls without the node resuming it, nudging it, or ringing for it.</summary>
public sealed class LegWatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly List<CommandRequest> _said = [];
    private readonly LegWatch _watch;

    /// <summary>Why the next say is refused; null to deliver it.</summary>
    private string? _refuse;

    public LegWatchTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _watch = new LegWatch(_state, Run, _time) { Pilot = "pilot --node-socket \"/tmp/n.sock\"" };
        _state.PutLeg(new LegRow
        {
            Flight = "TIA1",
            Name = "parser",
            Order = 1,
            Goal = "Parse the ephemeris",
            DoneWhen = "The parser tests pass",
            Checklist = [new CheckItem { Text = "Write it", Done = true }, new CheckItem { Text = "Test it" }],
            State = LegState.Flying,
            Worker = "du1-tia1-parser",
            WorkerJob = "a1b2c3d4",
            StartedAt = Start,
        });
    }

    private Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken)
    {
        _said.Add(command);
        if (command.Verb == Verbs.FinishLeg)
        {
            // The node's own finish for a worker: it records the leg Done, or is refused in words of its own, apart from the say's refusal.
            if (_refuseFinish is null)
            {
                _state.PutLeg(_state.Legs("TIA1").Single() with { State = LegState.Done });
            }
            return Task.FromResult(_state.Complete(command, _refuseFinish));
        }
        return Task.FromResult(_state.Complete(command, _refuse));
    }

    /// <summary>Why the node's own finish is refused; null to record the leg Done.</summary>
    private string? _refuseFinish;

    private void FailedWithResumeMark() =>
        _state.PutLeg(_state.Legs("TIA1").Single() with
        {
            Recheck = new LegRecheck { Check = "dotnet test", Since = Start, By = "du1-tia1-parser", Report = "all done", Resume = true },
        });

    private CardRow[] FailedCards() => [.. Open().Where(c => c.Kind == LegWatch.Failed)];

    // ---- a worker that died while the node runs its finish, or while work of its own is open, rings nothing (#1903) ----

    [Fact]
    public async Task AFailedWorkerWhoseFinishTheNodeRunsRingsNothingAndStaysQuietOnceTheLegIsDone()
    {
        Worker(SessionState.Failed);
        FailedWithResumeMark();

        await _watch.LookAsync(Ct);
        await _watch.WhenNodeFinishesEndAsync();

        Open().ShouldBeEmpty();
        _state.Legs("TIA1").Single().State.ShouldBe(LegState.Done);

        _time.Advance(TimeSpan.FromMinutes(10));
        await _watch.LookAsync(Ct);
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedWorkerWhoseFinishTheNodeRunsIsToldOnceItIsRefusedAndASayRefusedTooLeavesExactlyOneRing()
    {
        Worker(SessionState.Failed);
        _refuseFinish = "the check failed";
        FailedWithResumeMark();

        await _watch.LookAsync(Ct);
        await _watch.WhenNodeFinishesEndAsync();
        Open().ShouldBeEmpty();

        await _watch.LookAsync(Ct);
        var say = _said.Single(c => c.Verb == Verbs.Say);
        say.Args[0].ShouldContain("the check failed");
        Open().ShouldBeEmpty();

        // The say refused too: the one ring of the tell, and no Failed card beside it, at once or past the grace.
        _said.Clear();
        _refuse = "no such session";
        _time.Advance(TimeSpan.FromMinutes(10));
        FailedWithResumeMark();
        await _watch.LookAsync(Ct);
        await _watch.WhenNodeFinishesEndAsync();
        await _watch.LookAsync(Ct);
        Open().ShouldHaveSingleItem().Title.ShouldContain("cannot be told its checks ended");

        _time.Advance(TimeSpan.FromMinutes(10));
        await _watch.LookAsync(Ct);
        Open().ShouldHaveSingleItem().Title.ShouldContain("cannot be told its checks ended");
    }

    [Fact]
    public async Task AFailedWorkerWithAHeldFinishRingsNothing()
    {
        Worker(SessionState.Failed);
        _state.PutLeg(_state.Legs("TIA1").Single() with { HeldFinish = new HeldFinish { By = "du1-tia1-parser", Since = Start, Until = Start.AddHours(1) } });

        await _watch.LookAsync(Ct);

        Open().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(JobState.Queued)]
    [InlineData(JobState.Running)]
    public async Task AFailedWorkerWithAJobOfItsOwnRingsNothing(JobState jobState)
    {
        Worker(SessionState.Failed);
        _state.PutJob(new JobRow
        {
            Id = "j40", Command = "dotnet build", Cwd = "/work/tia1", Kind = JobKind.Run, State = jobState, Owner = "a1b2c3d4", OwnerName = "du1-tia1-parser",
            LogPath = "/tmp/j40.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        });

        await _watch.LookAsync(Ct);

        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedWorkerWithARecordedWaitRingsNothing()
    {
        Worker(SessionState.Failed);
        _state.PutLeg(_state.Legs("TIA1").Single() with { Wait = new LegWait { Path = Path.Combine(Path.GetTempPath(), "pil1903-never-" + Guid.NewGuid().ToString("N")), Since = Start } });

        await _watch.LookAsync(Ct);

        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedWorkerWithACheckJobOfItsLegAndNoOwnerRingsNothing()
    {
        Worker(SessionState.Failed);
        _state.PutJob(new JobRow
        {
            Id = "j41", Command = "dotnet test", Cwd = "/work/tia1", Kind = JobKind.Check, State = JobState.Running, Flight = "TIA1", Leg = "parser",
            LogPath = "/tmp/j41.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        });

        await _watch.LookAsync(Ct);

        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedCardRaisedBeforeTheNodeTakesTheFinishUpIsClosedOnTheLookThatTakesItUp()
    {
        Worker(SessionState.Failed);
        await _watch.LookAsync(Ct);
        var card = FailedCards().ShouldHaveSingleItem();

        FailedWithResumeMark();
        await _watch.LookAsync(Ct);
        await _watch.WhenNodeFinishesEndAsync();

        FailedCards().ShouldBeEmpty();
        var closed = _state.Cards().Single(c => c.Id == card.Id);
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldContain("the node runs the finish");
    }

    [Fact]
    public async Task AFailedWorkerWithNoFinishWaitOrJobOfItsOwnRingsAsBefore()
    {
        Worker(SessionState.Failed);

        await _watch.LookAsync(Ct);

        FailedCards().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AWaitingWorkerWhosePendingCallIsKnownRingsWithWhatItWantsAndTheToolInBrackets()
    {
        Worker(SessionState.Waiting, waitingFor: "permission to use Bash");
        _state.PutSession(_state.Sessions().Single() with { Asking = "Bash: git push origin main" });

        await _watch.LookAsync(Ct);

        var card = Open().Single(c => c.Kind == LegWatch.Waiting);
        card.Title.ShouldBe("TIA1/parser's worker wants to run: git push origin main (Bash)");
        card.Detail.ShouldNotBeNull().ShouldStartWith("it wants to run: git push origin main (Bash);");
        card.Summary.ShouldNotBeNull().ShouldStartWith("The worker of TIA1/parser wants to run: git push origin main (Bash).");
        SummaryMatchesChoices(card);
    }

    // ---- a permission prompt rings once it has outlasted Claude Code's own limit, a question at the first look (#2086) ----

    private void Prompted(string waitingFor = "permission to use Bash", string? asking = "Bash: rm -rf $DIR")
    {
        Worker(SessionState.Waiting, waitingFor: waitingFor);
        _state.PutSession(_state.Sessions().Single() with { Asking = asking, WaitingSince = _time.GetUtcNow() });
    }

    [Fact]
    public async Task APermissionPromptThatEndsInsideTheLimitRingsNothing()
    {
        Prompted();
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);

        Worker(SessionState.Working);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);

        _state.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task APermissionPromptThatOutlastsTheLimitRingsOnceWithTheCallInItsTitle()
    {
        Prompted();
        await _watch.LookAsync(Ct);
        _time.Advance(_watch.PromptPatience - TimeSpan.FromSeconds(1));
        await _watch.LookAsync(Ct);
        _state.Cards().ShouldBeEmpty();

        _time.Advance(TimeSpan.FromSeconds(31));
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(30));
        await _watch.LookAsync(Ct);

        var card = _state.Cards().ShouldHaveSingleItem();
        card.Title.ShouldBe("TIA1/parser's worker wants to run: rm -rf $DIR (Bash)");
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain("the prompt has stood 3 min and outlasted Claude Code's own limit");
        detail.ShouldNotContain("cannot go on");
    }

    [Fact]
    public async Task AQuestionRingsAtTheFirstLook()
    {
        Prompted(waitingFor: "Which branch?", asking: null);

        await _watch.LookAsync(Ct);

        Open().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("the worker cannot go on until it is answered");
    }

    private void Worker(SessionState state, DateTimeOffset? lastResponse = null, string? apiError = null, DateTimeOffset? resetsAt = null, string? waitingFor = null, long context = 0, string id = "a1b2c3d4", string? lastTurnEnd = null, string? model = null, string? account = null) =>
        _state.PutSession(new SessionRow
        {
            LastTurnEnd = lastTurnEnd,
            Id = id,
            SessionId = id + "-0000-4000-8000-000000000000",
            Name = "du1-tia1-parser",
            Kind = SessionKind.Background,
            Cwd = "/work/tia1",
            Role = SessionRole.Worker,
            Flight = "TIA1",
            Leg = "parser",
            ContextTokens = context,
            ContextWindow = 200_000,
            State = state,
            WaitingFor = waitingFor,
            SpendWeighted = 0,
            ApiError = apiError,
            ApiErrorResetsAt = resetsAt,
            Model = model,
            Account = account,
            LastResponseAt = lastResponse ?? Start,
            StartedAt = Start,
        });

    // ---- a stop the account limit's early end made stale is resumed at once (PIL1770) ----

    private const string Opus = "claude-opus-5-5";

    private static readonly TimeSpan Far = TimeSpan.FromHours(30);

    private async Task StopOnALimitAsync(string? account = "a@example.org")
    {
        Worker(SessionState.Idle, apiError: "usage_limit_reached", resetsAt: Start.AddHours(30), model: Opus, account: account);
        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();
        Handled().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.LimitWait);
        _time.Advance(TimeSpan.FromMinutes(10));
    }

    private void ResumedEarlyOnce()
    {
        var say = _said.ShouldHaveSingleItem();
        (say.Verb, say.Target).ShouldBe((Verbs.Say, "session/a1b2c3d4"));
        say.Args[0].ShouldContain("limit that stopped you has ended");
        Open().ShouldBeEmpty();
        var resumed = Handled().Single(c => c.Kind == "worker-resumed");
        resumed.Title.ShouldContain("ended early");
        resumed.Detail.ShouldNotBeNull().ShouldContain("before its reset");
    }

    [Fact]
    public async Task AWorkerStoppedOnALimitThatALaterSessionOfTheSameAccountAndFamilyAnsweredThroughIsResumedAtOnce()
    {
        await StopOnALimitAsync();
        _state.PutSession(new SessionRow
        {
            Id = "new00000", SessionId = "new00000-0000-4000-8000-000000000000", Name = "du1-zz9-planner", Kind = SessionKind.Background, Cwd = "/work/zz",
            Role = SessionRole.Planner, Flight = "ZZ9", State = SessionState.Idle, ContextTokens = 1_000, ContextWindow = 200_000, SpendWeighted = 0, Model = Opus, Account = "a@example.org",
            StartedAt = _time.GetUtcNow(), LastRequestAt = _time.GetUtcNow(), LastResponseAt = _time.GetUtcNow().AddMinutes(1),
        });

        await _watch.LookAsync(Ct);

        ResumedEarlyOnce();
        Handled().Single(c => c.Kind == "worker-resumed").Detail.ShouldNotBeNull().ShouldContain("later turn was answered");

        // Resumed once: the same stop a look later neither says again nor rings.
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkerStoppedOnALimitThatAPersonLiftedIsResumedAtOnce()
    {
        await StopOnALimitAsync();
        _watch.Outage.Lift(_time.GetUtcNow(), "you", null).ShouldBeTrue();

        await _watch.LookAsync(Ct);

        ResumedEarlyOnce();
    }

    [Fact]
    public async Task AWorkerStoppedOnALimitOfALoginThatChangedIsResumedAtOnce()
    {
        await StopOnALimitAsync();
        _watch.Outage.AccountChanged(_time.GetUtcNow());

        await _watch.LookAsync(Ct);

        ResumedEarlyOnce();
    }

    [Fact]
    public async Task AWorkerThatRanUnderAnotherAccountThanTheCurrentOneIsResumedOnTheFirstLook()
    {
        _state.PutUsage(new UsageRow { Account = new AccountRow { Email = "b@example.org" }, ReadAt = Start });
        Worker(SessionState.Idle, apiError: "usage_limit_reached", resetsAt: Start.AddHours(30), model: Opus, account: "a@example.org");

        await _watch.LookAsync(Ct);

        ResumedEarlyOnce();
        Handled().Single(c => c.Kind == "worker-resumed").Detail.ShouldNotBeNull().ShouldSatisfyAllConditions(d => d.ShouldContain("another Claude account"), d => d.ShouldNotContain("@"));
    }

    [Fact]
    public async Task AStopInsideALiveLimitKeepsItsLimitWaitLineAndSaysNothing()
    {
        _state.PutUsage(new UsageRow { Account = new AccountRow { Email = "a@example.org" }, ReadAt = Start });
        await StopOnALimitAsync();
        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Open().Where(c => c.Kind != "account-limit").ShouldBeEmpty();
        Handled().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.LimitWait);
    }

    [Fact]
    public async Task AnEarlyResumeThatDidNotTakeWaitsForTheResetAndResumesOnceThere()
    {
        _state.PutUsage(new UsageRow { Account = new AccountRow { Email = "b@example.org" }, ReadAt = Start });
        Worker(SessionState.Idle, apiError: "usage_limit_reached", resetsAt: Start.AddHours(30), model: Opus, account: "a@example.org");
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);

        // Still stopped on the same reset: no ring, no second early resume, the LimitWait line said once.
        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        Open().ShouldBeEmpty();
        Handled().Count(c => c.Kind == LegWatch.LimitWait).ShouldBe(1);

        _time.Advance(Far + TimeSpan.FromMinutes(3));
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(2);
        _said[1].Args[0].ShouldContain("limit that stopped you has reset");
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task APerMinuteRateLimitStopIsNeverResumedEarly()
    {
        _state.PutUsage(new UsageRow { Account = new AccountRow { Email = "b@example.org" }, ReadAt = Start });
        Worker(SessionState.Idle, apiError: "rate_limit", resetsAt: Start.AddHours(2), model: Opus, account: "a@example.org");

        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Handled().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.LimitWait);
    }

    private CardRow[] Open() => _state.Cards(openOnly: true);

    private CardRow[] Handled() => [.. _state.Cards().Where(c => c.Bin == CardBin.Handled)];

    // ---- a worker the node or a person ended is never nudged (#1737, second fix) ----

    private SessionLedger EndedLedger(string endReason, string by)
    {
        var ledger = new SessionLedger(null, _time);
        _watch.Ledger = ledger;
        ledger.Adopt(_state.Sessions().Single());
        ledger.Stopped(["a1b2c3d4"], endReason, by);
        return ledger;
    }

    private async Task LookPastTheGraceAndTheNudgesAsync()
    {
        for (var i = 0; i < _watch.MaxNudges + 3; i++)
        {
            _time.Advance(_watch.IdleGrace + TimeSpan.FromMinutes(1));
            await _watch.LookAsync(Ct);
        }
    }

    [Fact]
    public async Task ANodeEndedLegDoneWorkerOfAFlyingLegIsRestartedOnceWithNoNudge()
    {
        HookWorkers();
        Silent("a1b2c3d4", SessionState.Ended);
        EndedLedger($"{SessionEndReasons.Watchtower}: {SessionEndReasons.LegDone}: its leg TIA1/parser is done", "node");

        _time.Advance(_watch.IdleGrace + TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        // The fresh worker is up and working; the old one's end is not read again.
        Worker(SessionState.Working, lastResponse: _time.GetUtcNow(), id: "fresh1");
        await LookPastTheGraceAndTheNudgesAsync();

        _said.Where(c => c.Verb == Verbs.Say).ShouldBeEmpty();
        _restartedWorkers.ShouldBe(["TIA1/parser"]);
        _state.Cards().Where(c => c.Title.Contains("stopped working")).ShouldBeEmpty();
        var told = Handled().Where(c => c.Kind == LegWatch.WorkerEndedRestarted).ShouldHaveSingleItem();
        told.Detail.ShouldNotBeNull().ShouldContain("node ended a1b2c3d4");
        Open().Where(c => c.Bin == CardBin.Ring && c.Kind == LegWatch.WorkerEnded).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkerAPersonEndedGetsNoNudgeAndOneRingNamingWhoEndedIt()
    {
        HookWorkers();
        Worker(SessionState.Ended);
        EndedLedger($"{SessionEndReasons.Person}: not this one", "sebastian");

        await LookPastTheGraceAndTheNudgesAsync();

        _said.Where(c => c.Verb == Verbs.Say).ShouldBeEmpty();
        _restartedWorkers.ShouldBeEmpty();
        var ring = Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        ring.Kind.ShouldBe(LegWatch.WorkerEnded);
        ring.Title.ShouldContain("sebastian");
        ring.Title.ShouldContain("not this one");
        ring.Title.ShouldNotContain("stopped working");
        ring.Choices.Select(c => c.Verb).ShouldBe([Verbs.GoAround]);
    }

    [Fact]
    public async Task ARefusedRestartRingsOnceNamingTheFailureAndTheOtherLegsAreStillLooked()
    {
        HookWorkers();
        _watch.RestartWorker = (_, _, _) => throw new FlightException("a legs start is already out for TIA1");
        Worker(SessionState.Ended);
        EndedLedger($"{SessionEndReasons.Watchtower}: {SessionEndReasons.LegDone}: its leg is done", "node");

        await LookPastTheGraceAndTheNudgesAsync();

        _said.Where(c => c.Verb == Verbs.Say).ShouldBeEmpty();
        var ring = Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        ring.Kind.ShouldBe(LegWatch.WorkerEnded);
        ring.Detail.ShouldNotBeNull().ShouldContain("a legs start is already out");
    }

    [Fact]
    public async Task AWorkerARebootPrepEndedRingsNoWorkerEndedCard()
    {
        HookWorkers();
        Worker(SessionState.Ended);
        EndedLedger($"{SessionEndReasons.Watchtower}: {SessionEndReasons.RebootPrep}; its state is in x.md", "node");

        await LookPastTheGraceAndTheNudgesAsync();

        _state.Cards().Where(c => c.Kind is LegWatch.WorkerEnded or LegWatch.WorkerEndedRestarted).ShouldBeEmpty();
        _restartedWorkers.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANodeEndedWorkerRingsNothingWhileALegsStartIsOut()
    {
        HookWorkers();
        _watch.LegsStarting = _ => true;
        Worker(SessionState.Ended);
        EndedLedger(SessionEndReasons.Finished, "node");

        await LookPastTheGraceAndTheNudgesAsync();

        _said.Where(c => c.Verb == Verbs.Say).ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind is LegWatch.WorkerEnded or LegWatch.WorkerEndedRestarted).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkerClaudeFinishedIsStillNudgedAsBefore()
    {
        HookWorkers();
        Worker(SessionState.Ended);
        EndedLedger(SessionEndReasons.Finished, SessionLedger.ClaudeEnded);

        await LookPastTheGraceAndTheNudgesAsync();

        _said.Any(c => c.Verb == Verbs.Say).ShouldBeTrue();
        _restartedWorkers.ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind is LegWatch.WorkerEnded or LegWatch.WorkerEndedRestarted).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkerTheUsageLimitStoppedIsResumedOnlyOnceItsLimitHasReset()
    {
        Worker(SessionState.Idle, apiError: "rate_limit", resetsAt: Start.AddHours(2));

        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();
        // The node resumes it itself, so nobody is asked: a Handled line, no open card.
        Open().ShouldBeEmpty();
        var wait = Handled().ShouldHaveSingleItem();
        (wait.Kind, wait.Subject).ShouldBe((LegWatch.LimitWait, "flight/TIA1/parser"));

        _time.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(3));
        await _watch.LookAsync(Ct);

        var say = _said.ShouldHaveSingleItem();
        (say.Verb, say.Target, say.Who).ShouldBe((Verbs.Say, "session/a1b2c3d4", "node"));
        say.Args[0].ShouldContain("limit that stopped you has reset");
        Open().ShouldBeEmpty();
        Handled().Select(c => c.Kind).Order().ShouldBe([LegWatch.LimitWait, "worker-resumed"]);

        // Still stopped on the same reset a look later: the resume did not take, so it rings rather than resuming again.
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        (Open().ShouldHaveSingleItem().Bin, Open()[0].Kind).ShouldBe((CardBin.Ring, LegWatch.Stopped));
    }

    [Fact]
    public async Task AStopWithNoResetTimeRingsAtOnce()
    {
        Worker(SessionState.Idle, apiError: "overloaded");

        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        var card = Open().ShouldHaveSingleItem();
        (card.Bin, card.Kind).ShouldBe((CardBin.Ring, LegWatch.Stopped));
        card.Title.ShouldBe("TIA1/parser's worker was stopped by the API: overloaded");
        card.Summary.ShouldBe("The worker of TIA1/parser was stopped by the API and no reset time is known. Telling it to carry on may get it going again; if it does not, a fresh worker takes the leg over from the branch.");
        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Tell the worker to carry on", Verbs.Say), (Verbs.RestartWorker, Verbs.GoAround)]);
    }

    private void Recheck(string? outcome) =>
        _state.PutLeg(_state.Legs("TIA1").Single() with { Recheck = new LegRecheck { Check = "dotnet test", Since = Start, Outcome = outcome } });

    [Fact]
    public async Task AnIdleWorkerWhoseFinishIsRerunningItsCheckIsNeitherNudgedNorRung()
    {
        // Four workers went idle on a finish the node answered queued, were nudged twice and rung (pilot #487, 2026-10-30).
        Worker(SessionState.Idle);
        Recheck(null);

        foreach (var _ in Enumerable.Range(0, 5))
        {
            _time.Advance(TimeSpan.FromMinutes(4));
            await _watch.LookAsync(Ct);
        }

        _said.ShouldBeEmpty();
        Open().ShouldBeEmpty();
        Handled().ShouldBeEmpty();
        _state.Legs("TIA1").Single().Recheck.ShouldNotBeNull().Outcome.ShouldBeNull();
    }

    [Fact]
    public async Task AFailedRerunsOutcomeIsSaidToItsWorkerOnceAndClearedWithNoNudgeAfterIt()
    {
        Worker(SessionState.Idle);
        var outcome = LegRecheck.FailedOutcome("dotnet test", 1, "Failed: 2, Passed: 40");
        Recheck(outcome);

        await _watch.LookAsync(Ct);

        var say = _said.ShouldHaveSingleItem();
        (say.Verb, say.Target, say.Who).ShouldBe((Verbs.Say, "session/a1b2c3d4", "node"));
        say.Args[0].ShouldBe(outcome);
        say.Args[0].ShouldContain("(1)");
        say.Args[0].ShouldContain("Failed: 2, Passed: 40");
        say.Args[0].ShouldContain("again");
        _state.Legs("TIA1").Single().Recheck.ShouldBeNull();
        Open().ShouldBeEmpty();

        // Said once: a later look says nothing more of it, and the worker, woken by it, is given its grace before a nudge.
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARerunThatEndedByTheLegChangingOrTheNodeRestartingTellsItsWorkerToFinishAgain(bool restarted)
    {
        Worker(SessionState.Idle);
        Recheck(restarted ? LegRecheck.RestartedOutcome("dotnet test") : LegRecheck.ChangedOutcome("dotnet test"));

        await _watch.LookAsync(Ct);

        var say = _said.ShouldHaveSingleItem();
        say.Args[0].ShouldContain(restarted ? "node restarted" : "leg changed");
        say.Args[0].ShouldContain("`leg finish done` again");
        _state.Legs("TIA1").Single().Recheck.ShouldBeNull();
    }

    [Fact]
    public async Task ARerunWhoseCheckJobCarriedOverTheRestartTellsItsWorkerToFinishAgainWhichWaitsOnThatJob()
    {
        Worker(SessionState.Idle);
        Recheck(LegRecheck.CarriedOutcome("dotnet test"));

        await _watch.LookAsync(Ct);

        var said = _said.ShouldHaveSingleItem().Args[0];
        said.ShouldContain("carried over the restart");
        said.ShouldContain("keeps its place");
        said.ShouldContain("`leg finish done` again");
        said.ShouldContain("waits on that same job");
        _state.Legs("TIA1").Single().Recheck.ShouldBeNull();
    }

    [Fact]
    public async Task ARerunOutcomeThatCannotBeSaidRingsIdleAndIsStillClearedSoItIsNotSaidTwice()
    {
        Worker(SessionState.Idle);
        Recheck(LegRecheck.ChangedOutcome("dotnet test"));
        _refuse = "no such session";

        await _watch.LookAsync(Ct);

        var card = Open().ShouldHaveSingleItem();
        (card.Bin, card.Kind).ShouldBe((CardBin.Ring, LegWatch.Idle));
        card.Title.ShouldBe("TIA1 is stuck: its worker cannot be told its checks ended");
        _state.Legs("TIA1").Single().Recheck.ShouldBeNull();
    }

    [Fact]
    public async Task AWorkerThatAnswersEachNudgeAndIdlesAgainIsRungAsAnsweringNotAsDeaf()
    {
        // TIA1241's worker waited on jobs it had handed to another node: it answered both nudges, and the ring said "to no
        // avail" under the last go-around's reason as its report (SE1, 2026-10-25).
        Worker(SessionState.Idle);
        foreach (var _ in Enumerable.Range(0, 2))
        {
            _time.Advance(TimeSpan.FromMinutes(4));
            await _watch.LookAsync(Ct);
            _time.Advance(TimeSpan.FromSeconds(30));
            Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        }
        _said.Count.ShouldBe(2);

        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        var card = Open().ShouldHaveSingleItem();
        card.Title.ShouldBe("TIA1 is stuck: its worker stopped working");
        card.Detail.ShouldNotBeNull().ShouldContain("it answered each");
        card.Detail.ShouldNotContain("to no avail");
    }

    [Theory]
    [InlineData("usage_limit_reached", "its last turn ended on usage_limit_reached; ")]
    [InlineData("end_turn", "its last turn ended on end_turn; ")]
    [InlineData("the Stop hook", "its last turn ended on the Stop hook; ")]
    [InlineData(null, "why its last turn ended is unknown; ")]
    public async Task AStuckWorkersCardNamesWhyItsLastTurnEndedOrSaysItIsUnknown(string? end, string said)
    {
        Worker(SessionState.Idle, lastTurnEnd: end);
        _time.Advance(TimeSpan.FromMinutes(10));
        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        var card = Open().ShouldHaveSingleItem();
        card.Title.ShouldBe("TIA1 is stuck: its worker stopped working");
        card.Detail.ShouldNotBeNull().ShouldContain(said);
    }

    [Fact]
    public async Task AWorkerThatAnsweredOnlyItsFirstNudgeIsSaidToHaveAnsweredOneOfThem()
    {
        Worker(SessionState.Idle);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        // It answers the first nudge.
        _time.Advance(TimeSpan.FromSeconds(30));
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        // Not the second.
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        Open().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("it answered 1 of them");
    }

    [Theory]
    [InlineData(JobState.Queued)]
    [InlineData(JobState.Running)]
    public async Task AWorkerWaitingOnItsLegsCheckJobIsNeitherNudgedNorRungFor(JobState jobState)
    {
        // A check job has the flight and leg and no owner, so the owner match missed it: the worker was nudged and rung for while its check ran.
        Worker(SessionState.Idle);
        _state.PutJob(new JobRow
        {
            Id = "j1", Command = "dotnet test", Cwd = "/work/tia1", Kind = JobKind.Check, Flight = "TIA1", Leg = "parser", State = jobState,
            LogPath = "/tmp/j1.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        });

        foreach (var _ in Enumerable.Range(0, 4))
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await _watch.LookAsync(Ct);
        }

        _said.ShouldBeEmpty();
        Open().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(JobState.Queued, true)]
    [InlineData(JobState.Running, true)]
    [InlineData(JobState.Queued, false)]
    public async Task AWorkerWithAJobOfItsOwnQueuedOrRunningIsNeitherNudgedNorRungFor(JobState jobState, bool byRowId)
    {
        Worker(SessionState.Idle);
        var worker = _state.Sessions().First();
        _state.PutJob(new JobRow
        {
            Id = "j2", Command = "dotnet build", Cwd = "/work/tia1", State = jobState, Owner = byRowId ? worker.Id : "c0000000", OwnerName = worker.Name,
            LogPath = "/tmp/j2.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        });

        foreach (var _ in Enumerable.Range(0, 4))
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await _watch.LookAsync(Ct);
        }

        _said.ShouldBeEmpty();
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkerWithARunningBackgroundTaskIsNotNudgedUntilTheTasksBoundPasses()
    {
        // The task's start is in the worker's transcript, under a profile of the test's own (#1834); no process runs.
        var root = Directory.CreateTempSubdirectory("legwatch-bg-").FullName;
        try
        {
            Worker(SessionState.Idle);
            var worker = _state.Sessions().Single();
            var folder = Path.Combine(root, "projects", "proj");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, worker.SessionId + ".jsonl"),
                $$"""{"type":"user","isSidechain":false,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"Command running in background with ID: bymoazd0i."}]},"toolUseResult":{"backgroundTaskId":"bymoazd0i"},"timestamp":"{{Start:yyyy-MM-ddTHH:mm:ss.fffZ}}"}"""
                + "\n");
            _watch.Background = new Pilot.Node.Sessions.BackgroundTaskBook(new Pilot.Node.Sessions.ClaudeProfile(root), _time);

            // Past IdleGrace and inside the bound: waiting on its own task, one Handled line at most, no nudge, no ring.
            foreach (var _ in Enumerable.Range(0, 3))
            {
                _time.Advance(TimeSpan.FromMinutes(4));
                await _watch.LookAsync(Ct);
            }
            _said.ShouldBeEmpty();
            Open().ShouldBeEmpty();
            _state.Cards().Count(c => c.Kind == "worker-waiting-job").ShouldBeLessThanOrEqualTo(1);

            // Past the bound the ladder is as ever.
            _time.Advance(TimeSpan.FromMinutes(10));
            await _watch.LookAsync(Ct);
            _said.ShouldNotBeEmpty();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private void EndedUntoldJob()
    {
        _state.PutJob(new JobRow
        {
            Id = "j9", Command = "dotnet test", Cwd = "/work/tia1", State = JobState.Succeeded, Owner = "a1b2c3d4", OwnerName = "du1-tia1-parser",
            LogPath = "/tmp/j9.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start, EndedAt = Start.AddMinutes(1), Told = false,
        });
    }

    [Fact]
    public async Task AnIdleWorkerWithAnEndedUntoldJobIsToldItAndNeitherNudgedNorRung()
    {
        // The hook goes through a real JobRunner's tell, as the node wires it (NodeApp.Services.cs).
        var root = Directory.CreateTempSubdirectory("legwatch-tell-").FullName;
        try
        {
            var jobs = new JobRunner(_state, new NodeOptions(Path.Combine(root, "n.sock"), Path.Combine(root, "data")), _time) { Say = Run };
            _watch.TellEndedJobs = jobs.TellUntoldOf;
            Worker(SessionState.Idle);
            EndedUntoldJob();
            _time.Advance(TimeSpan.FromMinutes(10));

            await _watch.LookAsync(Ct);

            _state.Jobs().Single(j => j.Id == "j9").Told.ShouldBeTrue();
            var told = _said.ShouldHaveSingleItem();
            told.Target.ShouldBe(Verbs.SessionTarget("a1b2c3d4"));
            told.Args.ShouldHaveSingleItem().ShouldContain("Your job j9");
            Open().ShouldBeEmpty();
            Handled().ShouldNotContain(c => c.Kind == "worker-nudged");
            Handled().ShouldContain(c => c.Kind == "worker-told-job");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AWorkerResumedOnItsToldJobIsGivenItsTurnAndTheGraceBeforeAnyNudge()
    {
        Worker(SessionState.Idle);
        _time.Advance(TimeSpan.FromMinutes(30));
        // The job ended a while ago and its outcome was told just now (#893): the resumed worker has not had its turn yet.
        var told = _time.GetUtcNow();
        _state.PutJob(new JobRow
        {
            Id = "j9", Command = "dotnet test", Cwd = "/work/tia1", State = JobState.Succeeded, Owner = "a1b2c3d4", OwnerName = "du1-tia1-parser",
            LogPath = "/tmp/j9.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start, EndedAt = told - TimeSpan.FromMinutes(20), Told = true, ToldAt = told,
        });
        _time.Advance(TimeSpan.FromMinutes(2));

        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Handled().ShouldNotContain(c => c.Kind == "worker-nudged");

        // Still no turn after the grace since the telling: now it is nudged, as any idle worker is.
        _time.Advance(TimeSpan.FromMinutes(3));
        await _watch.LookAsync(Ct);
        _said.ShouldHaveSingleItem();
        Handled().ShouldContain(c => c.Kind == "worker-nudged");
    }

    [Fact]
    public async Task AnIdleWorkerWhoseEndedJobCouldNotBeToldFallsThroughToTheNudge()
    {
        Worker(SessionState.Idle);
        EndedUntoldJob();
        _watch.TellEndedJobs = (_, _) => Task.FromResult(false);
        _time.Advance(TimeSpan.FromMinutes(10));

        await _watch.LookAsync(Ct);

        _said.ShouldHaveSingleItem();
        Handled().ShouldContain(c => c.Kind == "worker-nudged");
    }

    [Fact]
    public async Task AnIdleWorkerWithNoUntoldJobIsStillNudgedWhenTheHookIsSet()
    {
        Worker(SessionState.Idle);
        _watch.TellEndedJobs = (_, _) => throw new InvalidOperationException("must not be called");
        _time.Advance(TimeSpan.FromMinutes(10));

        await _watch.LookAsync(Ct);

        _said.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnIdleWorkerIsLeftItsGraceThenNudgedTwiceThenRungFor()
    {
        Worker(SessionState.Idle);

        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(3));
        await _watch.LookAsync(Ct);
        var nudge = _said.ShouldHaveSingleItem().Args[0];
        nudge.ShouldContain("1 of 2 steps are not ticked yet");
        nudge.ShouldContain("pilot --node-socket \"/tmp/n.sock\" leg finish done");
        // The same limit the brief gives: failed only for what stops the Done-when.
        nudge.ShouldContain("if something stops the Done-when");

        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(2);
        Handled().Length.ShouldBe(2);
        Open().ShouldBeEmpty();

        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(2);
        var card = Open().ShouldHaveSingleItem();
        (card.Bin, card.Kind).ShouldBe((CardBin.Ring, LegWatch.Idle));
        // The golden card (#797): what happened, what to do, and two short verbs; the step count and the nudges are the detail's.
        card.Title.ShouldBe("TIA1 is stuck: its worker stopped working");
        card.Summary.ShouldBe("The worker of TIA1/parser stopped with its leg unfinished. A nudge may get it going again; if it does not, a fresh worker takes the leg over from the branch.");
        card.Choices.Select(c => c.Label).ShouldBe(["Nudge the worker", Verbs.RestartWorker]);
        card.Detail.ShouldNotBeNull().ShouldContain("1 of 2 steps");
        // c3646 of the cards-panel capture is this card, as SE1 raised it for PIL716/failure-investigation.
        CardsPanelFixture.ShouldMatch("c3646", card, names: [("TIA1/parser", "PIL716/failure-investigation"), ("TIA1", "PIL716")]);
    }

    private void Flight(FlightState state) => _state.PutFlight(new FlightRow
    {
        Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Title = "Parse it", Branch = "flight/tia1", Worktree = "/r/.claude/worktrees/TIA1",
        Base = "origin/main", State = state, CreatedAt = Start, LandedAt = state == FlightState.Landed ? Start : null,
    });

    // c3651, 2026-11-06: TIA2000 landed and its cards closed, yet its leg review-notes-2 was still flying with an idle worker, so the watch rang again.
    [Fact]
    public async Task AFlyingLegOfALandedFlightRaisesNoCardWhereTheSameLegOfAFlyingFlightRings()
    {
        Worker(SessionState.Idle);
        _time.Advance(TimeSpan.FromMinutes(10));

        Flight(FlightState.Flying);
        foreach (var _ in Enumerable.Range(0, 4))
        {
            await _watch.LookAsync(Ct);
        }
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.Idle);

        // It lands: its cards close with it, and the leg is still flying with the worker idle.
        _state.CloseCardsAbout(Verbs.FlightTarget("TIA1"), "TIA1 landed");
        Flight(FlightState.Landed);
        var said = _said.Count;
        var cards = _state.Cards().Count(c => c.Kind != LegWatch.StraySession);
        foreach (var _ in Enumerable.Range(0, 4))
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            await _watch.LookAsync(Ct);
        }

        // The worker's session still runs, so the stray watch may offer to stop it: that card is about the session, not the leg.
        AboutTheFlight().ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind != LegWatch.StraySession).ShouldBe(cards);
        _said.Count.ShouldBe(said);
    }

    private CardRow[] AboutTheFlight() => Open().Where(c => c.Subject.StartsWith(Verbs.FlightTarget("TIA1"), StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task ACardAboutALegRaisedBeforeItsFlightLandsIsClosedAtTheLandingAndNotRaisedAgain()
    {
        Worker(SessionState.Idle);
        Flight(FlightState.Flying);
        _time.Advance(TimeSpan.FromMinutes(10));
        foreach (var _ in Enumerable.Range(0, 4))
        {
            await _watch.LookAsync(Ct);
        }
        var card = Open().ShouldHaveSingleItem();
        card.Subject.ShouldBe("flight/TIA1/parser");

        _state.CloseCardsAbout(Verbs.FlightTarget("TIA1"), "TIA1 landed");
        Flight(FlightState.Landed);
        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        AboutTheFlight().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnIdleWorkerWithRoomRingsAndItsDetailSaysItIsIdleWithRoom()
    {
        Worker(SessionState.Idle, context: 20_000);
        _time.Advance(TimeSpan.FromMinutes(10));
        foreach (var _ in Enumerable.Range(0, 3))
        {
            await _watch.LookAsync(Ct);
        }

        var card = Open().ShouldHaveSingleItem();
        (card.Bin, card.Kind).ShouldBe((CardBin.Ring, LegWatch.Idle));
        card.Detail.ShouldNotBeNull().ShouldContain("; idle with room in its context (10% of its window used) and no job of its own running; ");
    }

    [Fact]
    public async Task AnIdleWorkerWaitingOnAJobOfItsOwnRaisesNoRingAndOneHandledLineSayingSo()
    {
        Worker(SessionState.Idle, context: 190_000);
        _state.PutJob(new JobRow
        {
            Id = "j3", Command = "dotnet test", Cwd = "/work/tia1", State = JobState.Running, Owner = "a1b2c3d4", OwnerName = "du1-tia1-parser",
            LogPath = "/tmp/j3.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        });
        _time.Advance(TimeSpan.FromMinutes(10));

        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        Open().ShouldBeEmpty();
        _said.ShouldBeEmpty();
        var line = Handled().ShouldHaveSingleItem();
        line.Kind.ShouldBe("worker-waiting-job");
        line.Title.ShouldBe("TIA1's worker is waiting for its job to end");
    }

    [Fact]
    public void AFullContextIdleWorkerIsClassifiedFullAndOneWithRoomAsRoom()
    {
        Worker(SessionState.Idle, context: 190_000);
        var leg = _state.Legs().First();
        _watch.ClassifyIdle(leg, _state.Sessions().First()).ShouldBe(LegWatch.IdleCause.Full);
        Worker(SessionState.Idle, context: 1_000);
        _watch.ClassifyIdle(leg, _state.Sessions().First()).ShouldBe(LegWatch.IdleCause.Room);
    }

    [Fact]
    public async Task ARefusedCompactionSendsTheLegRoundOnTheNextLook()
    {
        Worker(SessionState.Idle, context: 190_000);
        _time.Advance(TimeSpan.FromMinutes(4));
        _refuse = "no such session";
        await _watch.LookAsync(Ct);
        _said.Single().Verb.ShouldBe(Verbs.Compact);
        _refuse = null;

        await _watch.LookAsync(Ct);

        _said.Count.ShouldBe(2);
        _said[1].Verb.ShouldBe(Verbs.GoAround);
        _said[1].Args[0].ShouldContain("context was full");
        _said.Any(c => c.Verb == Verbs.Say).ShouldBeFalse();
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACompactionThatNeverAnswersIsSpentAfterTheWaitAndTheLegGoesRound()
    {
        Worker(SessionState.Idle, context: 190_000);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);

        _time.Advance(LegWatch.CompactWait);
        await _watch.LookAsync(Ct);

        _said.Count.ShouldBe(2);
        _said[1].Verb.ShouldBe(Verbs.GoAround);
    }

    [Fact]
    public async Task AnIdleWorkerWaitingOnAJobOfItsLegAloneRaisesNoRing()
    {
        Worker(SessionState.Idle, context: 1_000);
        _state.PutJob(new JobRow
        {
            Id = "j4", Command = "dotnet test", Cwd = "/work/tia1", State = JobState.Queued, Owner = "zzzz", OwnerName = "someone-else",
            Flight = "TIA1", Leg = "parser", LogPath = "/tmp/j4.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        });
        _time.Advance(TimeSpan.FromMinutes(10));

        await _watch.LookAsync(Ct);

        Open().ShouldBeEmpty();
        Handled().ShouldHaveSingleItem().Kind.ShouldBe("worker-waiting-job");
    }

    [Fact]
    public async Task AnIdleWorkerAtNinetyFivePercentIsCompactedAndNotNudged()
    {
        Worker(SessionState.Idle, context: 190_000);
        _time.Advance(TimeSpan.FromMinutes(4));

        await _watch.LookAsync(Ct);

        var compact = _said.ShouldHaveSingleItem();
        (compact.Verb, compact.Target, compact.Who).ShouldBe((Verbs.Compact, "session/a1b2c3d4", "node"));
        compact.Args[0].ShouldContain("job summaries");
        _said.Any(c => c.Verb == Verbs.Say).ShouldBeFalse();
        Open().ShouldBeEmpty();
        Handled().ShouldHaveSingleItem().Kind.ShouldBe("worker-compacted");

        // Idle on and not yet answered: neither nudged nor compacted twice.
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnIdleWorkerStillFullAfterItsCompactionIsReplacedByAGoAroundAndAReplacementThatFillsAgainRings()
    {
        Worker(SessionState.Idle, context: 190_000);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _said.Single().Verb.ShouldBe(Verbs.Compact);

        // It answered the compaction and is idle, still full.
        _time.Advance(TimeSpan.FromMinutes(4));
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow(), context: 192_000);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        _said.Count.ShouldBe(2);
        var around = _said[1];
        (around.Verb, around.Target, around.Who).ShouldBe((Verbs.GoAround, "flight/TIA1/parser", "node"));
        around.Args[0].ShouldContain("context was full");
        around.Args[0].ShouldContain("96%");
        Open().ShouldBeEmpty();
        Handled().Select(c => c.Kind).ShouldContain("worker-replaced");

        // The go-around gave the leg a fresh worker, which fills and stalls too: rung, naming the full context.
        _state.PutLeg(_state.Legs("TIA1").Single() with { WorkerJob = "e5f6a7b8" });
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow(), context: 185_000, id: "e5f6a7b8");
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        // The first worker is a duplicate of the redone leg now: the node ends it itself (PIL1206), nothing else is said.
        _said.Count.ShouldBe(3);
        _said[2].Verb.ShouldBe(Verbs.EndSession);
        var card = Open().ShouldHaveSingleItem();
        (card.Bin, card.Kind).ShouldBe((CardBin.Ring, LegWatch.Idle));
        card.Title.ShouldBe("TIA1 is stuck: its worker's memory is full again");
        card.Title.ShouldNotContain("nudged");
    }

    [Fact]
    public async Task AnIdleWorkerUnderNinetyPercentIsNudgedAsBefore()
    {
        Worker(SessionState.Idle, context: 170_000);
        _time.Advance(TimeSpan.FromMinutes(4));

        await _watch.LookAsync(Ct);

        _said.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Say);
        Handled().ShouldHaveSingleItem().Kind.ShouldBe("worker-nudged");
    }

    [Fact]
    public async Task ANudgeTheNodeCannotDeliverRings()
    {
        Worker(SessionState.Ended);
        _refuse = "the folder is gone";
        _time.Advance(TimeSpan.FromMinutes(10));

        await _watch.LookAsync(Ct);

        var card = Open().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegWatch.Idle);
        // The reason is the detail's; the title says what happened.
        card.Detail.ShouldNotBeNull().ShouldEndWith("idle with room in its context (0% of its window used) and no job of its own running; the node tried to nudge it: the folder is gone");
        card.Title.ShouldBe("TIA1 is stuck: its worker stopped and cannot be nudged");
    }

    [Fact]
    public async Task AWaitingWorkerRingsWithItsQuestionAndTheCardClosesWhenItWorksAgain()
    {
        Worker(SessionState.Waiting, waitingFor: "permission to run rm -rf build");

        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        var card = Open().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegWatch.Waiting);
        card.Title.ShouldBe("TIA1/parser's worker waits on you for permission to run rm -rf build");
        card.Detail.ShouldNotBeNull().ShouldStartWith("permission to run rm -rf build;");
        card.Summary.ShouldBe("The worker of TIA1/parser waits on you for an answer. Answering in its own session lets this worker go on with the call; a fresh start stops this one and starts another on the leg from the branch.");
        card.Choices.Select(c => c.Label).ShouldBe([Verbs.RestartWorker]);

        Worker(SessionState.Working);
        await _watch.LookAsync(Ct);
        Open().ShouldBeEmpty();
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe("working again");
    }

    /// <summary>The work of its own a Waiting worker may wait on (PIL800): what the leg or the node holds that ends by itself and wakes it.</summary>
    public enum OwnWork { RecordedWait, UntoldRecheck, CheckJob, OwnJobByRow, OwnJobByName, OtherJobOfTheLeg }

    public static TheoryData<OwnWork, JobState> OwnWorks => new()
    {
        { OwnWork.RecordedWait, JobState.Queued },
        { OwnWork.UntoldRecheck, JobState.Queued },
        { OwnWork.CheckJob, JobState.Queued },
        { OwnWork.CheckJob, JobState.Running },
        { OwnWork.OwnJobByRow, JobState.Queued },
        { OwnWork.OwnJobByRow, JobState.Running },
        { OwnWork.OwnJobByName, JobState.Running },
        { OwnWork.OtherJobOfTheLeg, JobState.Running },
    };

    private void PutOwnWork(OwnWork work, JobState jobState)
    {
        JobRow Job(string id, JobKind kind = JobKind.Run, string? owner = null, string? ownerName = null, string? flight = null, string? leg = null) => new()
        {
            Id = id, Command = "dotnet test", Cwd = "/work/tia1", Kind = kind, State = jobState, Owner = owner, OwnerName = ownerName, Flight = flight, Leg = leg,
            LogPath = $"/tmp/{id}.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        };
        switch (work)
        {
            case OwnWork.RecordedWait:
                _state.PutLeg(_state.Legs("TIA1").Single() with { Wait = new LegWait { Path = Path.Combine(Path.GetTempPath(), "pil800-never-" + Guid.NewGuid().ToString("N")), Since = Start } });
                break;
            case OwnWork.UntoldRecheck:
                Recheck(null);
                break;
            case OwnWork.CheckJob:
                _state.PutJob(Job("j10", JobKind.Check, flight: "TIA1", leg: "parser"));
                break;
            case OwnWork.OwnJobByRow:
                _state.PutJob(Job("j11", owner: "a1b2c3d4", ownerName: "du1-tia1-parser"));
                break;
            case OwnWork.OwnJobByName:
                _state.PutJob(Job("j12", owner: "c0000000", ownerName: "du1-tia1-parser"));
                break;
            default:
                _state.PutJob(Job("j13", owner: "zzzz", ownerName: "someone-else", flight: "TIA1", leg: "parser"));
                break;
        }
    }

    [Theory]
    [MemberData(nameof(OwnWorks))]
    public async Task AWaitingWorkerThatWaitsOnItsOwnWorkRaisesNoWaitingRing(OwnWork work, JobState jobState)
    {
        // The worker reported blocked on work the node ends by itself (a leg's check job, its own build, a wait it recorded, the check
        // rerun of its finish): that is a normal wait, as an idle worker's, and not "waits on you".
        Worker(SessionState.Waiting, waitingFor: "waiting for my build to finish");
        PutOwnWork(work, jobState);

        foreach (var _ in Enumerable.Range(0, 4))
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await _watch.LookAsync(Ct);
        }

        Open().ShouldBeEmpty();
        _said.ShouldBeEmpty();
        // The once-only Handled line is the idle worker's for a job of its own (by row, name or leg), and no line for the leg's wait, recheck or check job.
        if (work is OwnWork.OwnJobByRow or OwnWork.OwnJobByName or OwnWork.OtherJobOfTheLeg)
        {
            var line = Handled().ShouldHaveSingleItem();
            line.Kind.ShouldBe("worker-waiting-job");
            line.Title.ShouldBe("TIA1's worker is waiting for its job to end");
            line.Detail.ShouldNotBeNull().ShouldContain("waiting on a job of its own");
        }
        else
        {
            Handled().ShouldBeEmpty();
        }
    }

    [Theory]
    [MemberData(nameof(OwnWorks))]
    public async Task AnOpenWaitingRingClosesOnceTheWorkerWaitsOnItsOwnWork(OwnWork work, JobState jobState)
    {
        Worker(SessionState.Waiting, waitingFor: "waiting for my build to finish");
        await _watch.LookAsync(Ct);
        var card = Open().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegWatch.Waiting);

        PutOwnWork(work, jobState);
        await _watch.LookAsync(Ct);

        Open().ShouldBeEmpty();
        var closed = _state.Cards().Single(c => c.Id == card.Id);
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldContain("it waits on its own work, not on you");
    }

    [Fact]
    public async Task AWaitingWorkerWithNoWorkOfItsOwnStillRingsWhateverElseRunsOnTheNode()
    {
        Worker(SessionState.Waiting, waitingFor: "permission to run rm -rf build");
        JobRow Job(string id, JobState state, JobKind kind = JobKind.Run, string? owner = null, string? ownerName = null, string? flight = null, string? leg = null) => new()
        {
            Id = id, Command = "dotnet test", Cwd = "/work/tia1", Kind = kind, State = state, Owner = owner, OwnerName = ownerName, Flight = flight, Leg = leg,
            LogPath = $"/tmp/{id}.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        };
        // An ended job of its own, a running job of someone else, and the check job of another leg are none of this worker's work.
        _state.PutJob(Job("j20", JobState.Succeeded, owner: "a1b2c3d4", ownerName: "du1-tia1-parser"));
        _state.PutJob(Job("j21", JobState.Running, owner: "zzzz", ownerName: "someone-else"));
        _state.PutJob(Job("j22", JobState.Running, JobKind.Check, flight: "TIA1", leg: "other"));

        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        var card = Open().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegWatch.Waiting);
        card.Title.ShouldBe("TIA1/parser's worker waits on you for permission to run rm -rf build");
        Handled().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("which branch should I use?", null, "TIA1/parser's worker waits on you for which branch should I use?")]
    [InlineData("permission to use Bash", "Bash: dotnet test", "TIA1/parser's worker wants to run: dotnet test (Bash)")]
    public async Task AWaitingWorkerThatAsksAPersonStillRingsWhileAJobOfItsOwnRuns(string waitingFor, string? asking, string title)
    {
        // No job answers a question or approves a tool call: the ring stays, as it did before a waiting worker could wait on its own work.
        Worker(SessionState.Waiting, waitingFor: waitingFor);
        _state.PutSession(_state.Sessions().Single() with { Asking = asking });
        _state.PutJob(new JobRow
        {
            Id = "j30", Command = "dotnet build", Cwd = "/work/tia1", State = JobState.Running, Owner = "a1b2c3d4", OwnerName = "du1-tia1-parser",
            LogPath = "/tmp/j30.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        });

        await _watch.LookAsync(Ct);

        var card = Open().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegWatch.Waiting);
        // A question keeps its own words; a permission prompt is said by the call it asks leave for.
        card.Title.ShouldBe(title);
        Handled().ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkerBlockedOnAnApprovalItCannotAskForInTheBackgroundStillRingsWhileAJobOfItsOwnRuns()
    {
        // Only a person can answer it (it has no question mark and no pending call), so no job of the worker's holds the ring back.
        Worker(SessionState.Waiting, waitingFor: SessionStates.BlockedWaitingFor);
        _state.PutJob(new JobRow
        {
            Id = "j31", Command = "dotnet build", Cwd = "/work/tia1", State = JobState.Running, Owner = "a1b2c3d4", OwnerName = "du1-tia1-parser",
            LogPath = "/tmp/j31.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start,
        });

        await _watch.LookAsync(Ct);

        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.Waiting);
        Handled().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedWorkerAndOneThatNeverShowedUpRing()
    {
        await _watch.LookAsync(Ct);
        Open().ShouldBeEmpty();

        // The first no-show is a restart (a start that did not take), the second rings.
        _time.Advance(TimeSpan.FromMinutes(5));
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(5));
        await _watch.LookAsync(Ct);
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.Missing);

        Worker(SessionState.Failed);
        await _watch.LookAsync(Ct);
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.Failed);
        _said.ShouldBeEmpty();
    }

    private SessionLedger RefusedLedger(bool refused)
    {
        var ledger = new SessionLedger(null, _time);
        _watch.Ledger = ledger;
        ledger.Adopt(_state.Sessions().Single());
        if (refused)
        {
            ledger.ResumeRefused(["a1b2c3d4"], "its saved state is missing");
        }
        return ledger;
    }

    [Fact]
    public async Task AFailedWorkerTheLedgerRecordsAsRefusedItsResumeGetsTheFreshStartOnly()
    {
        Worker(SessionState.Failed);
        RefusedLedger(refused: true);

        await _watch.LookAsync(Ct);

        var card = Open().Single(c => c.Kind == LegWatch.Failed);
        card.Choices.ShouldHaveSingleItem().Label.ShouldBe(Verbs.RestartWorker);
        SummaryMatchesChoices(card);
    }

    [Fact]
    public async Task AStoppedWorkerTheLedgerRecordsAsRefusedItsResumeGetsTheFreshStartOnlyToo()
    {
        // The ledger is read for every worker card kind, not only Failed (#1766).
        Worker(SessionState.Idle, apiError: "overloaded");
        RefusedLedger(refused: true);

        await _watch.LookAsync(Ct);

        var card = Open().Single(c => c.Kind == LegWatch.Stopped);
        card.Choices.ShouldHaveSingleItem().Label.ShouldBe(Verbs.RestartWorker);
        SummaryMatchesChoices(card);
    }

    [Fact]
    public async Task AnOpenFailedCardOfferingCarryOnLosesItOnceTheRefusalIsRecorded()
    {
        Worker(SessionState.Failed);
        var ledger = RefusedLedger(refused: false);
        await _watch.LookAsync(Ct);
        var before = Open().Single(c => c.Kind == LegWatch.Failed);
        before.Choices.ShouldContain(c => c.Verb == Verbs.Say);

        ledger.ResumeRefused(["a1b2c3d4"], "its saved state is missing");
        await _watch.LookAsync(Ct);

        var after = Open().Single(c => c.Kind == LegWatch.Failed);
        after.Id.ShouldBe(before.Id);
        after.Choices.ShouldHaveSingleItem().Label.ShouldBe(Verbs.RestartWorker);
        SummaryMatchesChoices(after);
    }

    [Fact]
    public async Task AWorkerRowThatEndedItsTurnThenFailedGoesTheIdlePathAndRingsNoFailedCard()
    {
        // What SessionRowBuilder makes of a failed job whose Stop hook fired after its resume: Ended after its turn.
        _state.PutSession(new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "du1-tia1-parser", Kind = SessionKind.Background,
            Cwd = "/work/tia1", Role = SessionRole.Worker, Flight = "TIA1", Leg = "parser", ContextTokens = 0, ContextWindow = 200_000,
            State = SessionState.Ended, SpendWeighted = 0, LastResponseAt = Start, StartedAt = Start,
            EndedBecause = SessionRowBuilder.TurnFinishedEnd + " (failed after its turn ended, stop held: files not committed)",
        });

        await _watch.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegWatch.Failed);

        // A real failure still rings.
        Worker(SessionState.Failed);
        await _watch.LookAsync(Ct);
        Open().ShouldContain(c => c.Kind == LegWatch.Failed);
    }

    [Fact]
    public async Task AReviewerThatStopsWithoutItsVerdictIsToldThenReviewedAfreshAndOnlyThenRings()
    {
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        _state.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/w", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = Start,
            Review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = "du1-tia1-review", ReviewerJob = "a1b2c3d4", StartedAt = Start },
        });
        Worker(SessionState.Working);
        _time.Advance(TimeSpan.FromMinutes(10));
        await _watch.LookAsync(Ct);
        Open().ShouldBeEmpty();

        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        // Told first, in its own session: nothing for the person yet (PIL274's stall only rang, and nobody pressed it).
        (_said.ShouldHaveSingleItem().Verb, _said[0].Target).ShouldBe((Verbs.Say, "session/a1b2c3d4"));
        Open().ShouldNotContain(c => c.Bin != CardBin.Handled);

        // Still idle a grace later: the node starts a fresh review itself.
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        (_said[^1].Verb, _said[^1].Target).ShouldBe((Verbs.StartReview, "flight/TIA1"));
        Open().ShouldNotContain(c => c.Bin != CardBin.Handled);

        // Stalled again after that: now it rings, with a fresh review as the way on. (The session row stands in for the fresh
        // reviewer the node's start-review put on the flight; the fake run does not swap ReviewerJob, the ladder is the same.)
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        var card = Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        (card.Kind, card.Subject, card.Title).ShouldBe((LegWatch.ReviewStalled, "flight/TIA1", "The review of TIA1 stopped without a verdict"));
        card.Summary.ShouldBe("The review of TIA1 stopped twice without a verdict. A fresh start is the way on.");
        card.Detail.ShouldNotBeNull().ShouldStartWith("it stopped 12 min ago without its verdict;");
        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Restart the reviewer", Verbs.StartReview)]);
        _said.Count.ShouldBe(2);
    }

    private void ReviewingFlight(JobState? job, DateTimeOffset? jobEnded = null)
    {
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        _state.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/w", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = Start,
            Review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = "du1-tia1-review", ReviewerJob = "a1b2c3d4", StartedAt = Start },
        });
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        if (job is { } state)
        {
            _state.PutJob(new JobRow
            {
                Id = "rj1", Command = "dotnet test", Cwd = "/r/w", State = state, Owner = "a1b2c3d4", OwnerName = "du1-tia1-review",
                LogPath = "/tmp/rj1.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start, EndedAt = jobEnded,
            });
        }
    }

    [Theory]
    [InlineData(JobState.Running)]
    [InlineData(JobState.Queued)]
    public async Task AReviewerIdleWithAJobOfItsOwnRunningOrQueuedIsNeitherToldNorRestartedNorRung(JobState job)
    {
        ReviewingFlight(job);
        _time.Advance(TimeSpan.FromMinutes(30));

        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Open().ShouldNotContain(c => c.Kind == LegWatch.ReviewStalled);
    }

    [Fact]
    public async Task AReviewerWhoseJobEndedRecentlyGetsTheGraceFromThenAndIsNotStalledYet()
    {
        ReviewingFlight(null);
        _time.Advance(TimeSpan.FromMinutes(30));
        _state.PutJob(new JobRow
        {
            Id = "rj1", Command = "dotnet test", Cwd = "/r/w", State = JobState.Succeeded, Owner = "a1b2c3d4", OwnerName = "du1-tia1-review",
            LogPath = "/tmp/rj1.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start, EndedAt = _time.GetUtcNow(),
        });
        _time.Advance(TimeSpan.FromMinutes(1));

        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Open().ShouldNotContain(c => c.Kind == LegWatch.ReviewStalled);
    }

    [Fact]
    public async Task AReviewerIdlePastTheGraceWithNoJobIsToldToGiveItsVerdict()
    {
        ReviewingFlight(null);
        _time.Advance(TimeSpan.FromMinutes(30));

        await _watch.LookAsync(Ct);

        (_said.ShouldHaveSingleItem().Verb, _said[0].Target).ShouldBe((Verbs.Say, "session/a1b2c3d4"));
    }

    private void ReviewerEndedAfterItsTurn(bool gone = true) =>
        _state.PutSession(_state.Sessions().Single(s => s.Id == "a1b2c3d4") with { State = SessionState.Ended, Gone = gone, LastResponseAt = _time.GetUtcNow() });

    private JobRow ReviewerJob(JobState job, DateTimeOffset? ended = null, DateTimeOffset? told = null) => new()
    {
        Id = "rj1", Command = "dotnet test", Cwd = "/r/w", State = job, Owner = "a1b2c3d4", OwnerName = "du1-tia1-review",
        LogPath = "/tmp/rj1.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = Start, EndedAt = ended, Told = told is not null, ToldAt = told,
    };

    [Theory]
    [InlineData(JobState.Running, true)]
    [InlineData(JobState.Queued, true)]
    [InlineData(JobState.Running, false)]
    public async Task AReviewerThatEndedItsTurnWithAJobOfItsOwnOpenIsNeitherToldNorRestartedNorRungAndKeepsItsJob(JobState job, bool gone)
    {
        ReviewingFlight(null);
        ReviewerEndedAfterItsTurn(gone);
        _state.PutJob(ReviewerJob(job));
        _time.Advance(TimeSpan.FromMinutes(30));

        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Open().ShouldNotContain(c => c.Kind == LegWatch.ReviewStalled);
        _state.Jobs().Single(j => j.Id == "rj1").State.ShouldBe(job);
    }

    [Fact]
    public async Task AnEndedReviewerWhoseJobEndedAndWasToldIsGivenItsTurnAndTheGraceBeforeAnySayOrRestart()
    {
        ReviewingFlight(null);
        ReviewerEndedAfterItsTurn();
        _time.Advance(TimeSpan.FromMinutes(30));
        // The job ended a while ago and its outcome was told just now: the resumed reviewer has not had its turn yet.
        _state.PutJob(ReviewerJob(JobState.Succeeded, ended: _time.GetUtcNow() - TimeSpan.FromMinutes(20), told: _time.GetUtcNow()));
        _time.Advance(TimeSpan.FromMinutes(2));

        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Open().ShouldNotContain(c => c.Kind == LegWatch.ReviewStalled);

        // Still no turn after the grace since the telling: now it is told, as any idle reviewer is.
        _time.Advance(TimeSpan.FromMinutes(3));
        await _watch.LookAsync(Ct);
        (_said.ShouldHaveSingleItem().Verb, _said[0].Target).ShouldBe((Verbs.Say, "session/a1b2c3d4"));
    }

    [Fact]
    public async Task AReviewerThatEndedItsTurnWithNoJobOfItsOwnIsStillToldToGiveItsVerdict()
    {
        ReviewingFlight(null);
        ReviewerEndedAfterItsTurn();
        _time.Advance(TimeSpan.FromMinutes(30));

        await _watch.LookAsync(Ct);

        (_said.ShouldHaveSingleItem().Verb, _said[0].Target).ShouldBe((Verbs.Say, "session/a1b2c3d4"));
    }

    [Fact]
    public async Task APrReviewerThatEndedItsTurnWithAJobOfItsOwnRunningIsLeftAlone()
    {
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        _state.PutPrReview(new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Url = "https://github.com/acme/widget/pull/7", Base = "main", Head = "4f2c9a01d6e8",
            ClonePath = "/r", Worktree = "/r/.claude/worktrees/review-widget-7", Reviewer = "du1-review-widget-7", ReviewerJob = "a1b2c3d4",
            State = PrReviewState.Reviewing, StartedAt = Start,
        });
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        ReviewerEndedAfterItsTurn();
        _state.PutJob(ReviewerJob(JobState.Running));
        _time.Advance(TimeSpan.FromMinutes(30));

        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Open().ShouldNotContain(c => c.Kind == LegWatch.ReviewStalled);
        _state.Jobs().Single(j => j.Id == "rj1").State.ShouldBe(JobState.Running);
    }

    [Fact]
    public async Task AValidatorThatEndedItsTurnWithAJobOfItsOwnRunningRingsNothing()
    {
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        _state.PutLeg(new LegRow
        {
            Flight = "TIA1", Name = "render", Order = 2, Goal = "Render it", DoneWhen = "It renders", State = LegState.Planned,
            Validation = LegValidation.Pending, Validator = "du1-tia1-render-validator", ValidatorJob = "a1b2c3d4",
        });
        _state.RaiseCard(CardBin.Handled, LegCommander.ValidatingKind, "flight/TIA1/render", "Validating TIA1/render");
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        ReviewerEndedAfterItsTurn();
        _state.PutJob(ReviewerJob(JobState.Running) with { OwnerName = "du1-tia1-parser" });
        _time.Advance(TimeSpan.FromMinutes(30));

        await _watch.LookAsync(Ct);

        Open().ShouldNotContain(c => c.Kind == LegWatch.ValidationStalled);
        _state.Jobs().Single(j => j.Id == "rj1").State.ShouldBe(JobState.Running);
    }

    [Fact]
    public async Task ALaterReviewRoundOfTheSameFlightIsToldAgainBeforeItIsRestartedOrRung()
    {
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        FlightRow Flight(ReviewRow? review) => new()
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/w", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = Start, Review = review,
        };
        ReviewRow Reviewing() => new() { State = ReviewState.Reviewing, Reviewer = "du1-tia1-review", ReviewerJob = "a1b2c3d4", StartedAt = _time.GetUtcNow() };

        _state.PutFlight(Flight(Reviewing()));
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        (_said[0].Verb, _said[1].Verb).ShouldBe((Verbs.Say, Verbs.StartReview));

        // A verdict lands (changes), fixes follow, and the next round starts: its first stall is told, not rung.
        _state.PutFlight(Flight(new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", ReviewerJob = "a1b2c3d4", StartedAt = Start }));
        await _watch.LookAsync(Ct);
        _state.PutFlight(Flight(Reviewing()));
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        _said.Count.ShouldBe(3);
        (_said[2].Verb, _said[2].Target).ShouldBe((Verbs.Say, "session/a1b2c3d4"));
        Open().Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();
    }

    private void PendingValidation()
    {
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        _state.PutLeg(new LegRow
        {
            Flight = "TIA1", Name = "render", Order = 2, Goal = "Render it", DoneWhen = "It renders", State = LegState.Planned,
            Validation = LegValidation.Pending, Validator = "du1-tia1-render-validator", ValidatorJob = "a1b2c3d4",
        });
        _state.RaiseCard(CardBin.Handled, LegCommander.ValidatingKind, "flight/TIA1/render", "Validating TIA1/render");
    }

    private async Task IdleValidatorTold()
    {
        PendingValidation();
        Worker(SessionState.Working);
        _time.Advance(TimeSpan.FromMinutes(10));
        await _watch.LookAsync(Ct);
        Open().ShouldBeEmpty();

        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
    }

    [Fact]
    public async Task AnIdleValidatorWithoutAnAnswerIsToldOnceAndNotRungAtIdleGrace()
    {
        await IdleValidatorTold();

        var say = _said.ShouldHaveSingleItem();
        (say.Verb, say.Target).ShouldBe((Verbs.Say, "session/a1b2c3d4"));
        Open().Where(c => c.Kind == LegWatch.ValidationStalled).ShouldBeEmpty();

        // Still inside the grace after the tell: nothing yet, and no second tell.
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task AValidatorThatStopsWithoutItsAnswerRingsWithGoAnywayAndRemove()
    {
        await IdleValidatorTold();
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        _said.Count.ShouldBe(1);
        var card = Open().ShouldHaveSingleItem();
        (card.Kind, card.Subject, card.Title).ShouldBe((LegWatch.ValidationStalled, "flight/TIA1/render", "TIA1 cannot start: its validator stopped without an answer"));
        card.Summary.ShouldBe("The check of TIA1/render against the tree never answered, so the leg cannot start. Fly it unchecked, or take the leg off the flight.");
        card.Detail.ShouldNotBeNull().ShouldStartWith("it stopped 8 min ago without its GO or NO-GO;");
        card.Choices.Select(c => (c.Label, c.Verb, c.Args.FirstOrDefault())).ShouldBe([("Start without validation", Verbs.StartLeg, "anyway"), ("Remove the leg", Verbs.RemoveLeg, "its validation stalled")]);
    }

    [Fact]
    public async Task AValidatorThatAnswersAfterTheTellRaisesNoCard()
    {
        await IdleValidatorTold();
        _state.PutLeg(_state.Legs().Single(l => l.Name == "render") with { Validation = LegValidation.Go });
        _time.Advance(TimeSpan.FromMinutes(10));
        await _watch.LookAsync(Ct);

        Open().ShouldBeEmpty();
        _said.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnAnsweredValidationStalledCardIsNotRaisedAgainWhileTheLegStaysPending()
    {
        await IdleValidatorTold();
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        var card = Open().ShouldHaveSingleItem();

        // Start without validation closes the card at once, but the leg leaves Planned/Pending only after the validator is stopped.
        _state.CloseCard(card.Id, "started without validation", "watchtower").ShouldBeTrue();
        _time.Advance(TimeSpan.FromSeconds(40));
        await _watch.LookAsync(Ct);

        Open().Where(c => c.Kind == LegWatch.ValidationStalled).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(LegState.Flying, LegValidation.Pending)]
    [InlineData(LegState.Done, LegValidation.Pending)]
    [InlineData(LegState.Planned, LegValidation.Go)]
    public async Task AValidationStalledCardStillOpenOnceItsLegMovedOnIsClosedAsTheNodesOwn(LegState state, LegValidation validation)
    {
        // pilot #1469: PIL1437's second card c33883 stayed open, offering Start without validation, over a leg that was flying.
        await IdleValidatorTold();
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        var card = Open().ShouldHaveSingleItem();

        _state.PutLeg(_state.Legs().Single(l => l.Name == "render") with { State = state, Validation = validation });
        await _watch.LookAsync(Ct);

        Open().Where(c => c.Kind == LegWatch.ValidationStalled).ShouldBeEmpty();
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe(LegWatch.ValidationMovedOn);
    }

    [Fact]
    public async Task AnyPrsReviewerIsWatchedAsAFlightsIs()
    {
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        _state.PutPrReview(new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Url = "https://github.com/acme/widget/pull/7", Base = "main", Head = "4f2c9a01d6e8",
            ClonePath = "/r", Worktree = "/r/.claude/worktrees/review-widget-7", Reviewer = "du1-review-widget-7", ReviewerJob = "a1b2c3d4",
            State = PrReviewState.Reviewing, StartedAt = Start,
        });
        Worker(SessionState.Working);
        _time.Advance(TimeSpan.FromMinutes(10));
        await _watch.LookAsync(Ct);
        Open().ShouldBeEmpty();

        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        // Told, then reviewed afresh by the node, then rung: as a flight's reviewer is.
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        (_said[^1].Verb, _said[^1].Target).ShouldBe((Verbs.ReviewPr, "pr/acme/widget#7"));
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        var card = Open().Where(c => c.Bin == CardBin.Ring).ShouldHaveSingleItem();
        (card.Kind, card.Subject, card.Title).ShouldBe((LegWatch.ReviewStalled, "pr/acme/widget#7", "The review of acme/widget#7 stopped without a verdict"));
        var again = card.Choices.ShouldHaveSingleItem();
        (again.Verb, again.Target).ShouldBe((Verbs.ReviewPr, "pr/acme/widget#7"));
    }

    [Fact]
    public async Task LegsNotFlyingAreNotWatched()
    {
        var leg = _state.Legs().Single();
        _state.PutLeg(leg with { State = LegState.Done });
        Worker(SessionState.Idle);
        _time.Advance(TimeSpan.FromHours(1));

        await _watch.LookAsync(Ct);

        (_said.Count, Open().Length).ShouldBe((0, 0));
    }

    private void Unplanned(string code = "PIL9") => _state.PutFlight(new FlightRow
    {
        Code = code, Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/pil9", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = Start,
    });

    private void Planner(SessionState state, DateTimeOffset lastResponse, bool gone = false) =>
        _state.PutSession(new SessionRow
        {
            Id = "e5f6a7b8",
            SessionId = "e5f6a7b8-0000-4000-8000-000000000000",
            Name = "du1-pil9-plan",
            Kind = SessionKind.Background,
            Cwd = "/r/pil9",
            Role = SessionRole.Planner,
            Flight = "PIL9",
            ContextTokens = 0,
            ContextWindow = 200_000,
            State = state,
            SpendWeighted = 0,
            LastResponseAt = lastResponse,
            Gone = gone,
            StartedAt = Start,
        });

    private readonly List<string> _stopped = [];
    private readonly List<string> _restarted = [];
    private (string Job, DateTimeOffset At)? _started;

    private void HookPlanners()
    {
        _watch.StartedPlanner = _ => _started;
        _watch.StopPlanner = (code, _) => { _stopped.Add(code); _started = null; return Task.CompletedTask; };
        _watch.RestartPlanner = (code, _) =>
        {
            _restarted.Add(code);
            _started = ("fresh" + _restarted.Count, _time.GetUtcNow());
            _state.RemoveSession("e5f6a7b8");
            return Task.CompletedTask;
        };
    }

    private void SilentPlanner() => _state.PutSession(new SessionRow
    {
        Id = "e5f6a7b8", SessionId = "e5f6a7b8-0000-4000-8000-000000000000", Name = "du1-pil9-plan", Kind = SessionKind.Background,
        Cwd = "/r/pil9", Role = SessionRole.Planner, Flight = "PIL9", ContextTokens = 0, ContextWindow = 200_000,
        State = SessionState.Working, SpendWeighted = 0, LastResponseAt = null, StartedAt = _time.GetUtcNow(),
    });

    [Fact]
    public async Task APlannerThatNeverTakesATurnIsStoppedAndStartedOnceMoreThenRungWhenTheSecondAlsoShowsNothing()
    {
        HookPlanners();
        Worker(SessionState.Working);
        Unplanned();
        SilentPlanner();
        _started = ("e5f6a7b8", Start);
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _restarted.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _restarted.ShouldBe(["PIL9"]);
        var handled = Handled().ShouldHaveSingleItem();
        (handled.Kind, handled.Title).ShouldBe((LegWatch.PlanStalled, "PIL9's planner (job e5f6a7b8) took no first turn and was started again"));

        // The second one never appears in the listing at all: same ladder, then the ring.
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _stopped.ShouldBeEmpty();
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _stopped.ShouldBe(["PIL9"]);
        _restarted.Count.ShouldBe(1);
        var ring = Open().ShouldHaveSingleItem();
        (ring.Bin, ring.Title).ShouldBe((CardBin.Ring, "PIL9's planner never took a turn, twice"));
        ring.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Plan PIL9 again", Verbs.PlanFlight)]);

        // A further look does not start a third.
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        _restarted.Count.ShouldBe(1);
        Open().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APlannerThatTakesItsFirstTurnWithinTheGraceIsLeftAlone()
    {
        HookPlanners();
        Worker(SessionState.Working);
        Unplanned();
        SilentPlanner();
        _time.Advance(TimeSpan.FromMinutes(2));
        _state.PutSession(_state.Sessions().Single(s => s.Id == "e5f6a7b8") with { ContextTokens = 12_000, LastResponseAt = _time.GetUtcNow() });
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);

        (_restarted.Count, _stopped.Count, _said.Count, Open().Length).ShouldBe((0, 0, 0, 0));
    }

    [Fact]
    public async Task AStartedPlannerThatNeverAppearsInTheListingFollowsTheSameLadder()
    {
        HookPlanners();
        Worker(SessionState.Working);
        Unplanned();
        _started = ("job1", Start);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _restarted.ShouldBe(["PIL9"]);
        Handled().ShouldHaveSingleItem().Title.ShouldContain("job1");
    }

    [Fact]
    public async Task AFlightWithNoLegsAndNoPlannerGetsOneAfterTheGraceAndRingsWhenThatFails()
    {
        // PIL221 sat flying with no legs and no planner for days, and nothing said so (SE1, 2026-10-28).
        Worker(SessionState.Working);
        Unplanned();
        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        var plan = _said.ShouldHaveSingleItem();
        (plan.Verb, plan.Target, plan.Who).ShouldBe((Verbs.PlanFlight, "flight/PIL9", "node"));
        Handled().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.PlanStalled);

        // The fresh planner never shows: a look within the grace does nothing, the next rings with Plan again.
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        var ring = Open().ShouldHaveSingleItem();
        (ring.Bin, ring.Kind, ring.Subject).ShouldBe((CardBin.Ring, LegWatch.PlanStalled, "flight/PIL9"));
        ring.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Plan PIL9 again", Verbs.PlanFlight)]);

        // Legs planned: the ring closes.
        _state.PutLeg(_state.Legs().Single() with { Flight = "PIL9", Name = "first" });
        await _watch.LookAsync(Ct);
        Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
    }

    [Fact]
    public async Task APlannerThatWaitsForAdmissionIsWaitingNeverStalledAndRingsNothing()
    {
        Worker(SessionState.Working);
        Unplanned();
        _state.UpdateFlight("PIL9", f => f with { Queued = "waiting for an Opus slot: 1 of 1 flying: du1-other" });

        _time.Advance(TimeSpan.FromHours(3));
        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Open().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
        Handled().Where(c => c.Kind == LegWatch.PlanStalled).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnIdlePlannerWithNoLegsIsToldToHandThemInThenRungNeverReplaced()
    {
        Worker(SessionState.Working);
        Unplanned();
        Planner(SessionState.Idle, Start);
        _time.Advance(TimeSpan.FromMinutes(4));

        await _watch.LookAsync(Ct);
        var say = _said.ShouldHaveSingleItem();
        (say.Verb, say.Target).ShouldBe((Verbs.Say, "session/e5f6a7b8"));
        say.Args[0].ShouldContain("planned command");

        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        var ring = Open().ShouldHaveSingleItem();
        (ring.Bin, ring.Kind).ShouldBe((CardBin.Ring, LegWatch.PlanStalled));
        ring.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Say);
    }

    [Fact]
    public async Task AnIdlePlannerWithNoProcessWasStoppedFromOutsideAndIsReplacedNotToldToFinish()
    {
        // PIL530: claude stop leaves the row idle with no process; it holds no role, so the next sweep starts a fresh planner.
        Worker(SessionState.Working);
        Unplanned();
        Planner(SessionState.Idle, Start, gone: true);
        _time.Advance(TimeSpan.FromMinutes(4));

        await _watch.LookAsync(Ct);

        var plan = _said.ShouldHaveSingleItem();
        (plan.Verb, plan.Target).ShouldBe((Verbs.PlanFlight, "flight/PIL9"));
    }

    [Fact]
    public async Task AFlightWithAnotherCardOpenAboutItIsLeftToThatCard()
    {
        Worker(SessionState.Working);
        Unplanned();
        _state.RaiseCard(CardBin.ForYou, "overlap", "flight/PIL9", "PIL9 looks like part of PIL8", null);
        _time.Advance(TimeSpan.FromMinutes(30));

        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        Open().ShouldHaveSingleItem().Kind.ShouldBe("overlap");
    }

    /// <summary>
    /// A stall ring's summary names the leg in plain words (CardLint) and never says again what a button says (#797): the buttons
    /// do that. It speaks of telling the worker to go on only when the card offers that.
    /// </summary>
    private static void SummaryMatchesChoices(CardRow card)
    {
        var summary = card.Summary.ShouldNotBeNull();
        summary.ShouldContain("TIA1/parser");
        CardLint.FirstLine(summary).ShouldBeEmpty();
        CardLint.ChoiceProse(summary, card.Choices.Select(c => c.Label)).ShouldBeEmpty();
        card.Choices.ShouldContain(c => c.Verb == Verbs.GoAround);
        if (!card.Choices.Any(c => c.Verb == Verbs.Say))
        {
            summary.ShouldNotContain("Resume");
            summary.ShouldNotContain("Nudge");
            summary.ShouldNotContain("carry on");
        }
    }

    [Fact]
    public async Task ANoResetStopRingsASummaryThatMatchesItsChoices()
    {
        // A usage-limit stop with no reset time, and the same stop once the resume did not take.
        Worker(SessionState.Idle, apiError: "overloaded");
        await _watch.LookAsync(Ct);
        var stopped = Open().ShouldHaveSingleItem();
        SummaryMatchesChoices(stopped);
        stopped.Summary.ShouldNotBeNull().ShouldNotContain("nothing to do");
    }

    [Fact]
    public async Task AUsageLimitStopAndItsFailedResumeRingSummariesMatchTheirChoices()
    {
        Worker(SessionState.Idle, apiError: "rate_limit", resetsAt: Start.AddHours(2));
        await _watch.LookAsync(Ct);
        Open().ShouldBeEmpty();
        Handled().Single(c => c.Kind == LegWatch.LimitWait).Summary.ShouldNotBeNull().ShouldContain("resumes it by itself");

        _time.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(3));
        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);
        var again = Open().Single(c => c.Kind == LegWatch.Stopped);
        SummaryMatchesChoices(again);
        again.Summary.ShouldNotBeNull().ShouldContain("still stopped");
    }

    [Fact]
    public async Task AWaitingFailedMissingAndIdleWorkersRingsSummariesMatchTheirChoices()
    {
        // No worker at all: the redo alone (after its one restart).
        _time.Advance(TimeSpan.FromMinutes(5));
        await _watch.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(5));
        await _watch.LookAsync(Ct);
        var missing = Open().ShouldHaveSingleItem();
        missing.Kind.ShouldBe(LegWatch.Missing);
        missing.Choices.ShouldHaveSingleItem();
        SummaryMatchesChoices(missing);

        // A waiting worker is answered in its own session: the redo alone.
        Worker(SessionState.Waiting, waitingFor: "permission to run rm -rf build");
        await _watch.LookAsync(Ct);
        var waiting = Open().Single(c => c.Kind == LegWatch.Waiting);
        waiting.Choices.ShouldHaveSingleItem();
        SummaryMatchesChoices(waiting);
        waiting.Summary.ShouldNotBeNull().ShouldContain("waits on you");
        waiting.Summary.ShouldNotBeNull().ShouldContain("lets this worker go on with the call");
        waiting.Summary.ShouldNotBeNull().ShouldContain("stops this one and starts another on the leg from the branch");

        Worker(SessionState.Failed);
        await _watch.LookAsync(Ct);
        SummaryMatchesChoices(Open().Single(c => c.Kind == LegWatch.Failed));

        // The worker's earlier wait ends when it works again (its open waiting ring would hold the stall ring, PIL1988).
        Worker(SessionState.Working);
        await _watch.LookAsync(Ct);

        // An idle worker, nudged twice, then rung for: Nudge is offered and named.
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        foreach (var _ in Enumerable.Range(0, 3))
        {
            _time.Advance(TimeSpan.FromMinutes(4));
            await _watch.LookAsync(Ct);
        }
        var idle = Open().Single(c => c.Kind == LegWatch.Idle);
        idle.Choices.Select(c => c.Label).ShouldBe(["Nudge the worker", Verbs.RestartWorker]);
        SummaryMatchesChoices(idle);
    }

    // ---- the plane's state on a worker's card (PIL1382) ----

    private async Task<CardRow> FailedCardAsync(int? commits, int ticked)
    {
        _watch.PlaneCommits = (_, _, _) => Task.FromResult(commits);
        _state.PutLeg(_state.Legs().Single() with
        {
            StartHead = "abc123",
            Checklist = [.. Enumerable.Range(0, 6).Select(i => new CheckItem { Text = $"step {i}", Done = i < ticked })],
        });
        Worker(SessionState.Failed);
        await _watch.LookAsync(Ct);
        return Open().Single(c => c.Kind == LegWatch.Failed);
    }

    [Fact]
    public async Task TheFailedCardSaysNothingWasCommittedWhenThePlaneHoldsNoNewCommit()
    {
        var card = await FailedCardAsync(0, 0);
        card.Title.ShouldContain("nothing committed since the leg started, 0 of 6 steps ticked");
        card.Detail.ShouldNotBeNull().ShouldContain("nothing committed since the leg started, 0 of 6 steps ticked");
    }

    [Fact]
    public async Task TheFailedCardNamesTheCommitsAndTheOpenStepsAndNeverSaysNoWork()
    {
        var card = await FailedCardAsync(3, 0);
        card.Title.ShouldContain("3 commits since the leg started, 0 of 6 steps ticked");
        card.Detail.ShouldNotBeNull().ShouldContain("3 commits since the leg started, 0 of 6 steps ticked");
        (card.Title + card.Detail).ShouldNotContain("no work");
    }

    [Fact]
    public async Task TheFailedCardNamesTheCommitsAndEverySteppedTickWhenAllAreTicked()
    {
        var card = await FailedCardAsync(4, 6);
        card.Title.ShouldContain("4 commits since the leg started, 6 of 6 steps ticked");
        card.Detail.ShouldNotBeNull().ShouldContain("4 commits since the leg started, 6 of 6 steps ticked");
    }

    [Fact]
    public async Task AnUnreadCommitCountIsSaidAsUnknownNeverAsNone()
    {
        var card = await FailedCardAsync(null, 1);
        card.Title.ShouldContain("unknown");
        card.Title.ShouldNotContain("nothing committed");
    }

    [Fact]
    public async Task ALegWithNoStartHeadSaysOnlyItsStepsAndReadsNoPlane()
    {
        var reads = 0;
        _watch.PlaneCommits = (_, _, _) => { reads++; return Task.FromResult<int?>(3); };
        _state.PutLeg(_state.Legs().Single() with
        {
            StartHead = null,
            Checklist = [.. Enumerable.Range(0, 6).Select(i => new CheckItem { Text = $"step {i}", Done = i < 2 })],
        });
        Worker(SessionState.Failed);
        await _watch.LookAsync(Ct);

        var card = Open().Single(c => c.Kind == LegWatch.Failed);
        card.Title.ShouldContain("2 of 6 steps ticked");
        (card.Title + card.Detail).ShouldNotContain("commit");
        (card.Title + card.Detail).ShouldNotContain("unknown");
        reads.ShouldBe(0);
    }

    // PIL1382 review notes: a read is for a card about to be raised.
    [Fact]
    public async Task ThePlaneIsReadOncePerCardNotOnEveryLookOfAWorkerWhoseCardIsAlreadyOpen()
    {
        var reads = 0;
        _watch.PlaneCommits = (_, _, _) => { reads++; return Task.FromResult<int?>(2); };
        _state.PutLeg(_state.Legs().Single() with { StartHead = "abc123" });
        Worker(SessionState.Failed);
        await _watch.LookAsync(Ct);
        Open().Single(c => c.Kind == LegWatch.Failed);
        reads.ShouldBe(1);

        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);
        reads.ShouldBe(1);
    }

    [Fact]
    public async Task ThePlaneIsNotReadForALegOfALandedFlightWhichRaisesNoCard()
    {
        var reads = 0;
        _watch.PlaneCommits = (_, _, _) => { reads++; return Task.FromResult<int?>(2); };
        _state.PutLeg(_state.Legs().Single() with { StartHead = "abc123" });
        Flight(FlightState.Landed);
        Worker(SessionState.Failed);
        await _watch.LookAsync(Ct);

        reads.ShouldBe(0);
        Open().Where(c => c.Kind == LegWatch.Failed).ShouldBeEmpty();
    }

    [Fact]
    public void TheRingJudgesRewordingPromptTellsTheBrainToKeepTheCountsAndNeverSayNoWork()
    {
        var prompt = RingJudge.WordingRequest("t", "3 commits since the leg started, 0 of 6 steps ticked", "nudge");
        prompt.ShouldContain("Keep the commit and step counts of the card exactly as given");
        prompt.ShouldContain("Never say a worker did no work");
    }

    // ---- the first-turn ladder for workers, validators and reviewers (PIL530) ----

    private readonly List<string> _restartedWorkers = [];
    private int _fresh;

    private void HookWorkers()
    {
        _watch.StopSession = (job, _) => { _stopped.Add(job); return Task.CompletedTask; };
        _watch.RestartWorker = (flight, leg, _) =>
        {
            _restartedWorkers.Add($"{flight}/{leg}");
            var row = _state.Legs(flight).Single(l => l.Name == leg);
            _stopped.Add(row.WorkerJob.ShouldNotBeNull());
            _state.RemoveSession(row.WorkerJob.ShouldNotBeNull());
            _state.PutLeg(row with { WorkerJob = "fresh" + ++_fresh, StartedAt = _time.GetUtcNow() });
            return Task.CompletedTask;
        };
    }

    private void Silent(string id, SessionState state = SessionState.Working, SessionRole role = SessionRole.Worker) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "du1-tia1-parser", Kind = SessionKind.Background, Cwd = "/work/tia1",
        Role = role, Flight = "TIA1", Leg = role == SessionRole.Worker ? "parser" : null, ContextTokens = 0, ContextWindow = 200_000, State = state,
        SpendWeighted = 0, LastResponseAt = null, StartedAt = _time.GetUtcNow(),
    });

    [Fact]
    public async Task AWorkerThatNeverTakesATurnIsStoppedAndStartedOnceThenRungWhenTheSecondShowsNothing()
    {
        HookWorkers();
        Silent("a1b2c3d4");
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _restartedWorkers.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _restartedWorkers.ShouldBe(["TIA1/parser"]);
        _stopped.ShouldBe(["a1b2c3d4"]);
        var handled = Handled().ShouldHaveSingleItem();
        (handled.Kind, handled.Title).ShouldBe((LegWatch.NeverTurned, "TIA1/parser's worker (job a1b2c3d4) took no first turn and was started again"));
        // Not counted as a go-around of the work, and never nudged.
        _state.Legs("TIA1").Single().GoArounds.ShouldBe(0);
        _said.ShouldBeEmpty();

        // The fresh one is listed and says nothing either.
        Silent("fresh1");
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        Open().ShouldBeEmpty();
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _stopped.ShouldBe(["a1b2c3d4", "fresh1"]);
        _restartedWorkers.Count.ShouldBe(1);
        var ring = Open().ShouldHaveSingleItem();
        (ring.Bin, ring.Kind, ring.Title).ShouldBe((CardBin.Ring, LegWatch.NeverTurned, "TIA1/parser's worker never took a turn after two starts"));
        ring.Choices.Select(c => c.Verb).ShouldBe([Verbs.GoAround]);
        _said.ShouldBeEmpty();

        // No third start, no repeat.
        _time.Advance(TimeSpan.FromMinutes(20));
        await _watch.LookAsync(Ct);
        (_restartedWorkers.Count, Open().Length, _said.Count).ShouldBe((1, 1, 0));
    }

    [Fact]
    public async Task AWorkerThatNeverShowsInTheListingIsRetriedOnceBeforeTheMissingRing()
    {
        HookWorkers();
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _restartedWorkers.ShouldBe(["TIA1/parser"]);
        Open().ShouldBeEmpty();
        Handled().ShouldHaveSingleItem().Kind.ShouldBe(LegWatch.NeverTurned);

        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _restartedWorkers.Count.ShouldBe(1);
        var ring = Open().ShouldHaveSingleItem();
        (ring.Kind, ring.Title).ShouldBe((LegWatch.Missing, "TIA1/parser's worker du1-tia1-parser never showed up, 4 min after it started"));
        ring.Detail.ShouldNotBeNull().ShouldContain("job fresh1");
    }

    [Fact]
    public async Task AWorkerThatTakesATurnWithinTheGraceIsLeftAloneAndTheIdleLadderIsAsBefore()
    {
        HookWorkers();
        Silent("a1b2c3d4");
        _time.Advance(TimeSpan.FromMinutes(2));
        _state.PutSession(_state.Sessions().Single() with { ContextTokens = 9_000, LastResponseAt = _time.GetUtcNow() });
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        (_restartedWorkers.Count, _stopped.Count, _said.Count, Open().Length).ShouldBe((0, 0, 0, 0));

        // It goes idle after that: nudged, as before.
        Worker(SessionState.Idle, lastResponse: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _said.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Say);
        _restartedWorkers.ShouldBeEmpty();
    }

    private void Reviewing(string job) => _state.PutFlight(new FlightRow
    {
        Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/w", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = Start,
        Review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = "du1-tia1-review", ReviewerJob = job, StartedAt = _time.GetUtcNow() },
    });

    [Fact]
    public async Task AReviewerThatNeverTakesATurnIsRestartedOnceThenRung()
    {
        HookWorkers();
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        Reviewing("rev1");
        Silent("rev1", role: SessionRole.Reviewer);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        // Started afresh through the existing review path, never told to finish a verdict it has not begun.
        (_said.ShouldHaveSingleItem().Verb, _said[0].Target).ShouldBe((Verbs.StartReview, "flight/TIA1"));
        Handled().ShouldHaveSingleItem().Title.ShouldBe("TIA1's reviewer (job rev1) took no first turn and was started again");
        Open().ShouldNotContain(c => c.Bin != CardBin.Handled);

        // The fresh reviewer is in place and shows nothing either.
        _state.RemoveSession("rev1");
        Reviewing("rev2");
        Silent("rev2", role: SessionRole.Reviewer);
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        _stopped.ShouldBe(["rev2"]);
        var ring = Open().Single(c => c.Bin == CardBin.Ring);
        (ring.Kind, ring.Title).ShouldBe((LegWatch.ReviewStalled, "TIA1's reviewer never took a turn after two starts"));
        ring.Choices.Select(c => c.Verb).ShouldBe([Verbs.StartReview]);
    }

    [Fact]
    public async Task AReviewerThatTakesATurnWithinTheGraceIsUntouched()
    {
        HookWorkers();
        _state.PutLeg(_state.Legs().Single() with { State = LegState.Done });
        Reviewing("rev1");
        Silent("rev1", role: SessionRole.Reviewer);
        _time.Advance(TimeSpan.FromMinutes(2));
        _state.PutSession(_state.Sessions().Single() with { ContextTokens = 5_000, LastResponseAt = _time.GetUtcNow() });
        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        (_said.Count, _stopped.Count, Open().Length, Handled().Length).ShouldBe((0, 0, 0, 0));
    }

    [Fact]
    public void TheNudgeTellsAWorkerOnlyAPersonCanUnblockToReportBlocked()
    {
        var nudge = _watch.Nudge(_state.Legs().First());

        nudge.ShouldContain("is not finished yet");
        nudge.ShouldContain("session report blocked");
    }

    // ---- the machine's sleep is not a worker gone quiet (#1889) ----

    [Fact]
    public async Task AWorkerIdleTenMinutesThatWereAllAsleepIsNotNudgedButOneIdleTenAwakeIs()
    {
        Worker(SessionState.Idle);
        _state.PutSlept(new SleptSpan(Start, Start + TimeSpan.FromMinutes(10)));
        _time.Advance(TimeSpan.FromMinutes(10));

        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _time.Advance(_watch.IdleGrace + TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _said.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AWakeBeforeTheSleepClocksTickIsNotAWorkerGoneQuietAsNobodyObservedTheJump()
    {
        // The clock's own tick has not run: the leg watch's read of the spans has the clock look first (NodeState.BeforeSleptRead).
        var clock = new SleepClock(_state, _time) { Tick = TimeSpan.FromMinutes(1) };
        _state.BeforeSleptRead = clock.Observe;
        clock.Observe();
        Worker(SessionState.Idle);
        _time.Advance(TimeSpan.FromHours(2));

        await _watch.LookAsync(Ct);

        _said.ShouldBeEmpty();
        _state.Slept().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AShowUpGraceThatPassedOnlyAsleepRingsNothing()
    {
        HookWorkers();
        Silent("a1b2c3d4");
        _state.PutSlept(new SleptSpan(Start, Start + TimeSpan.FromMinutes(30)));
        _time.Advance(TimeSpan.FromMinutes(30));

        await _watch.LookAsync(Ct);

        _restartedWorkers.ShouldBeEmpty();
        Open().ShouldBeEmpty();
    }
}
