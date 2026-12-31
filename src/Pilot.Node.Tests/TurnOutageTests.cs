using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>An account switch or a general stall is one outage with one card, and the first-turn ladders hold while it lasts (PIL791).</summary>
public sealed class TurnOutageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 11, 6, 19, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly TurnOutage _outage;
    private readonly LegWatch _watch;
    private readonly List<string> _restarted = [];
    private readonly List<string> _restartedPlanners = [];
    private readonly List<string> _stopped = [];

    public TurnOutageTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _outage = new TurnOutage(_state);
        _watch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _time)
        {
            Pilot = "pilot",
            Outage = _outage,
            StopSession = (job, _) => { _stopped.Add(job); return Task.CompletedTask; },
            RestartWorker = (flight, leg, _) => { _restarted.Add($"{flight}/{leg}"); return Task.CompletedTask; },
            RestartPlanner = (code, _) => { _restartedPlanners.Add(code); return Task.CompletedTask; },
        };
        foreach (var (name, job, order) in new[] { ("parser", "a1b2c3d4", 1), ("solver", "e5f6a7b8", 2) })
        {
            _state.PutLeg(new LegRow
            {
                Flight = "TIA1", Name = name, Order = order, Goal = name, DoneWhen = "it works", Checklist = [new CheckItem { Text = "Do it" }],
                State = LegState.Flying, Worker = "du1-tia1-" + name, WorkerJob = job, StartedAt = Start,
            });
        }
    }

    [Fact]
    public void LimitSayNamesTheDayOfAResetDaysAwayAndTheClockAloneForOneLaterTheSameLocalDay()
    {
        _outage.LimitSayAt(Start).ShouldBeNull();

        var farDay = Start.AddDays(6).ToLocalTime();
        // 15:00 local, so a minute before it is the same local day in any zone.
        var far = new DateTimeOffset(farDay.Date.AddHours(15), farDay.Offset).ToUniversalTime();
        _outage.OpenLimit(far, "the week's cap", Start);
        var day = far.ToLocalTime().ToString("ddd d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        _outage.LimitSayAt(Start).ShouldBe($"the account is on its usage limit until {day}, so it waits until then");

        // Said on the reset's own local day, the same reset reads as the clock alone.
        var clock = far.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        _outage.LimitSayAt(far.AddMinutes(-1)).ShouldBe($"the account is on its usage limit until {clock}, so it waits until then");
    }

    private void Session(string id, string leg, long context = 0, DateTimeOffset? response = null, DateTimeOffset? started = null, bool gone = false) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "du1-tia1-" + leg, Kind = SessionKind.Background, Cwd = "/work/tia1",
        Role = SessionRole.Worker, Flight = "TIA1", Leg = leg, ContextTokens = context, ContextWindow = 200_000,
        State = gone ? SessionState.Idle : SessionState.Working, Gone = gone,
        SpendWeighted = 0, LastResponseAt = response, StartedAt = started ?? Start,
    });

    // A flight in the air with no legs, which is its planner's (the planner path of the watch), and a planner session of it.
    private void FlyUnplanned() => _state.PutFlight(new FlightRow
    {
        Code = "TIA2", Repo = "tianwen", RepoPath = "/r", Issue = 2, Branch = "flight/tia2", Worktree = "/r/w", Base = "main", State = FlightState.Flying, CreatedAt = Start,
    });

    private void Planner(string id, DateTimeOffset started, long context = 0) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "du1-tia2-planner", Kind = SessionKind.Background, Cwd = "/work/tia2",
        Role = SessionRole.Planner, Flight = "TIA2", ContextTokens = context, ContextWindow = 200_000, State = SessionState.Working,
        SpendWeighted = 0, LastResponseAt = null, StartedAt = started,
    });

    private LegRow Leg(string name) => _state.Legs().Single(l => l.Name == name);

    private CardRow[] Open() => _state.Cards(openOnly: true);

    [Fact]
    public void AnAccountChangeOpensOneOutageWithOneCardAndATurnLaterEndsItAndKeepsTheWindow()
    {
        _outage.IsOpen.ShouldBeFalse();
        _time.Advance(TimeSpan.FromMinutes(55));
        _outage.AccountChanged(_time.GetUtcNow());
        _outage.AccountChanged(_time.GetUtcNow());

        _outage.IsOpen.ShouldBeTrue();
        _outage.Since.ShouldBe(Start.AddMinutes(55));
        var card = Open().ShouldHaveSingleItem();
        (card.Bin, card.Kind, card.Subject).ShouldBe((CardBin.ForYou, "turns-outage", Verbs.NodeTarget));
        card.Title.ShouldStartWith("Sessions are not taking turns since ");
        card.Title.Length.ShouldBeLessThanOrEqualTo(70);
        card.Summary.ShouldNotBeNull().ShouldContain("the account changed");

        // A session whose last turn was before the outage does not end it.
        Session("a1b2c3d4", "parser", context: 5_000, response: Start.AddMinutes(10));
        _outage.Look(_state.Sessions(), _time.GetUtcNow());
        _outage.IsOpen.ShouldBeTrue();

        _time.Advance(TimeSpan.FromMinutes(3));
        Session("a1b2c3d4", "parser", context: 5_000, response: _time.GetUtcNow());
        _outage.Look(_state.Sessions(), _time.GetUtcNow());

        _outage.IsOpen.ShouldBeFalse();
        Open().ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == TurnOutage.CardKind).State.ShouldBe(CardState.Closed);
        _outage.LastWindow.ShouldBe((Start.AddMinutes(55), Start.AddMinutes(58)));
    }

    [Fact]
    public void ARealLoginChangeSeenByTheUsageReaderOpensTheOutage()
    {
        var folder = Directory.CreateTempSubdirectory("turn-outage").FullName;
        try
        {
            var account = Path.Combine(folder, ".claude.json");
            File.WriteAllText(account, """{"oauthAccount":{"emailAddress":"a@example.com"}}""");
            var reader = new UsageReader(_state, Path.Combine(folder, "rate-limits.json"), _time) { AccountFile = account, Outage = _outage };
            reader.Read();
            _outage.IsOpen.ShouldBeFalse();

            File.WriteAllText(account, """{"oauthAccount":{"emailAddress":"b@example.com"}}""");
            _time.Advance(TimeSpan.FromMinutes(1));
            reader.Read();

            _outage.IsOpen.ShouldBeTrue();
            _outage.Since.ShouldBe(_time.GetUtcNow());
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void TwoSubjectsWithNoFirstTurnWithinTenMinutesOpenAnOutageAndOneAloneDoesNot()
    {
        _outage.Observe("flight/TIA1/parser", Start);
        _outage.Observe("flight/TIA1/parser", Start.AddMinutes(1));
        _outage.IsOpen.ShouldBeFalse();
        Open().ShouldBeEmpty();

        _outage.Observe("flight/TIA1/solver", Start.AddMinutes(4));
        _outage.IsOpen.ShouldBeTrue();
        Open().ShouldHaveSingleItem().Summary.ShouldNotBeNull().ShouldContain("2 sessions showed no first turn");
    }

    /// <summary>A subject that took its turn after all no longer counts: a second stalled one within the window is then one stuck session, not an outage (the review of #972).</summary>
    [Fact]
    public void ASubjectThatTurnedNoLongerCountsTowardAnOutage()
    {
        _outage.Observe("flight/TIA1/parser", Start);
        _outage.Turned("flight/TIA1/parser");

        _outage.Observe("flight/TIA1/solver", Start.AddMinutes(4));
        _outage.IsOpen.ShouldBeFalse();
        Open().ShouldBeEmpty();
    }

    [Fact]
    public void TwoSubjectsMoreThanTenMinutesApartAreTwoStuckSessionsNotAnOutage()
    {
        _outage.Observe("flight/TIA1/parser", Start);
        _outage.Observe("flight/TIA1/solver", Start.AddMinutes(11));

        _outage.IsOpen.ShouldBeFalse();
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task StalledSessionsOpenOneOutageAndGetNoRestartAndNoPerSessionCardWhileItLasts()
    {
        Session("a1b2c3d4", "parser");
        Session("e5f6a7b8", "solver");

        // Past the first-turn grace: both would be restarted one by one; instead the second one's stall opens the outage first.
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);

        _outage.IsOpen.ShouldBeTrue();
        // The first ladder to look already acted (one subject alone is a stuck session); the second is held and one outage card is up.
        _restarted.Count.ShouldBe(1);
        Open().Where(c => c.Kind == TurnOutage.CardKind).ShouldHaveSingleItem();
        var restartsBefore = _restarted.Count;

        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(4));
            await _watch.LookAsync(Ct);
        }

        _restarted.Count.ShouldBe(restartsBefore);
        _stopped.ShouldBeEmpty();
        Open().Select(c => c.Kind).ShouldBe([TurnOutage.CardKind]);
        _state.Cards().Count(c => c.Kind == TurnOutage.CardKind).ShouldBe(1);
        _state.Cards().Where(c => c.Kind is LegWatch.NeverTurned or LegWatch.ReviewStalled or LegWatch.PlanStalled && c.Bin == CardBin.Ring).ShouldBeEmpty();
    }

    [Fact]
    public async Task ATurnAfterTheOutageStartedEndsItThroughTheWatchAndClosesTheCard()
    {
        Session("a1b2c3d4", "parser");
        Session("e5f6a7b8", "solver");
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _outage.IsOpen.ShouldBeTrue();
        var since = _outage.Since.ShouldNotBeNull();

        // The first look after opening takes the baseline; a later turn (context grows) ends it.
        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _outage.IsOpen.ShouldBeTrue();

        _time.Advance(TimeSpan.FromMinutes(1));
        Session("e5f6a7b8", "solver", context: 12_000);
        await _watch.LookAsync(Ct);

        _outage.IsOpen.ShouldBeFalse();
        Open().Where(c => c.Kind == TurnOutage.CardKind).ShouldBeEmpty();
        _outage.LastWindow.ShouldBe((since, _time.GetUtcNow()));
    }

    [Fact]
    public void WithNoOutageOpenEveryStartPassesTheProbe()
    {
        _outage.Probe("start-leg flight/TIA1/parser", Start).ShouldBeTrue();
        _outage.Probe("start-leg flight/TIA1/solver", Start).ShouldBeTrue();
    }

    [Fact]
    public async Task AWorkerAndAPlannerStartedInsideTheOutageAreRestartedOnceWhenItEndsNotRungForAndASessionThatTookATurnIsLeftAlone()
    {
        FlyUnplanned();
        _outage.AccountChanged(Start);

        // Starts that fell in the outage: the parser's worker and TIA2's planner, one minute in, and no turn from either.
        _time.Advance(TimeSpan.FromMinutes(1));
        var inside = _time.GetUtcNow();
        _state.PutLeg(Leg("parser") with { StartedAt = inside });
        Session("a1b2c3d4", "parser", started: inside);
        Session("e5f6a7b8", "solver");
        Planner("c3c3c3c3", inside);
        await _watch.LookAsync(Ct);

        // Well past the first-turn grace, the outage still lasts: nothing is restarted, nothing rung for.
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _outage.IsOpen.ShouldBeTrue();
        _restarted.ShouldBeEmpty();
        _restartedPlanners.ShouldBeEmpty();

        // The solver's worker takes a turn: the outage ends, and the two starts that fell in it are redone, once each, at the same look.
        _time.Advance(TimeSpan.FromMinutes(1));
        Session("e5f6a7b8", "solver", context: 12_000);
        await _watch.LookAsync(Ct);

        _outage.IsOpen.ShouldBeFalse();
        _restarted.ShouldBe(["TIA1/parser"]);
        _restartedPlanners.ShouldBe(["TIA2"]);
        _stopped.ShouldBeEmpty();
        Open().ShouldBeEmpty();
        _state.Cards().Where(c => c.Bin == CardBin.Handled && c.Kind == LegWatch.NeverTurned).ShouldHaveSingleItem()
            .Title.ShouldBe("TIA1/parser's worker was started again: no session took a turn");
        _state.Cards().Where(c => c.Bin == CardBin.Handled && c.Kind == LegWatch.PlanStalled).ShouldHaveSingleItem()
            .Title.ShouldBe("TIA2's planner was started again: no session took a turn");

        // The node's fresh starts replace the old ones (the old worker's process is stopped by the restart; the planner's already on its
        // first turn): another look redoes nothing again.
        _time.Advance(TimeSpan.FromMinutes(1));
        var fresh = _time.GetUtcNow();
        _state.PutLeg(Leg("parser") with { WorkerJob = "f0f0f0f0", StartedAt = fresh });
        Session("a1b2c3d4", "parser", started: inside, gone: true);
        Session("f0f0f0f0", "parser", started: fresh);
        Planner("b2b2b2b2", fresh, context: 5_000);
        await _watch.LookAsync(Ct);
        _restarted.Count.ShouldBe(1);
        _restartedPlanners.Count.ShouldBe(1);

        // And the redo did not count against the ladder: the fresh worker that shows nothing is on its first rung, restarted, not rung for.
        _time.Advance(TimeSpan.FromMinutes(4));
        await _watch.LookAsync(Ct);
        _restarted.ShouldBe(["TIA1/parser", "TIA1/parser"]);
        _stopped.ShouldBeEmpty();
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task StartsTheOutageHeldAreRestartedOnceAtItsEndEvenWhenStartedBeforeItAndASessionThatTookATurnIsLeftAlone()
    {
        FlyUnplanned();
        // Both workers and TIA2's planner were started at the beginning and showed nothing; an account switch is found ten minutes on.
        Session("a1b2c3d4", "parser");
        Session("e5f6a7b8", "solver");
        Planner("c3c3c3c3", Start);
        _time.Advance(TimeSpan.FromMinutes(10));
        _outage.AccountChanged(_time.GetUtcNow());

        await _watch.LookAsync(Ct);
        _restarted.ShouldBeEmpty();
        _restartedPlanners.ShouldBeEmpty();
        Open().ShouldHaveSingleItem().Kind.ShouldBe(TurnOutage.CardKind);

        // The planner takes a turn: the outage ends. The two workers were held by it, so each is restarted once; the planner is left alone.
        _time.Advance(TimeSpan.FromMinutes(2));
        Planner("c3c3c3c3", Start, context: 30_000);
        await _watch.LookAsync(Ct);

        _outage.IsOpen.ShouldBeFalse();
        _restarted.Order().ShouldBe(["TIA1/parser", "TIA1/solver"]);
        _restartedPlanners.ShouldBeEmpty();
        _stopped.ShouldBeEmpty();
        Open().ShouldBeEmpty();
    }

    // The family-cap branches of EndedEarly (PIL1770, R1.3): an Opus worker stopped on Opus's own weekly cap while the account's week read 84 %.
    private const string CapMail = "b@example.org";
    private const string Opus = "claude-opus-5-5";
    private static readonly DateTimeOffset CapWeek = Start.AddDays(6).AddHours(11);

    private static SessionRow CapRow(string id, DateTimeOffset startedAt) => new()
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "du1-tia1-" + id, Kind = SessionKind.Background, Cwd = "/work/tia1",
        Role = SessionRole.Worker, Flight = "TIA1", ContextTokens = 1_000, ContextWindow = 200_000, State = SessionState.Idle,
        SpendWeighted = 0, StartedAt = startedAt, Model = Opus, Account = CapMail,
    };

    private static SessionRow CapStopped(string id, DateTimeOffset startedAt, DateTimeOffset lastResponse) =>
        CapRow(id, startedAt) with { Gone = true, ApiError = "usage_limit_reached", ApiErrorResetsAt = CapWeek, LastRequestAt = lastResponse, LastResponseAt = lastResponse };

    private void JudgeCaps()
    {
        var sessions = _state.Sessions();
        _outage.JudgeLimit(sessions, _time.GetUtcNow());
        _outage.Look(sessions, _time.GetUtcNow(), _state.Usage());
    }

    // Opens Opus's cap from a stopped Opus worker; returns that worker's row.
    private SessionRow OpenOpusCap()
    {
        _state.PutUsage(new UsageRow
        {
            Account = new AccountRow { Email = CapMail },
            FiveHour = new UsageWindow { UsedPercent = 30, ResetsAt = Start.AddHours(3) },
            SevenDay = new UsageWindow { UsedPercent = 84, ResetsAt = CapWeek },
            ReadAt = Start.AddMinutes(-1),
        });
        var stopped = CapStopped("op100000", Start.AddHours(-1), Start.AddMinutes(-5));
        _state.PutSession(stopped);
        JudgeCaps();
        _outage.CapOf("Opus", _time.GetUtcNow()).ShouldNotBeNull().Until.ShouldBe(CapWeek);
        _outage.LimitUntil.ShouldBeNull();
        return stopped;
    }

    // An Opus session started after the cap was seen answers a turn asked after it: the cap ends by evidence.
    private void EndOpusCapByATurn()
    {
        _time.Advance(TimeSpan.FromMinutes(5));
        _state.PutSession(CapRow("op200000", _time.GetUtcNow().AddMinutes(-1)) with { LastRequestAt = _time.GetUtcNow(), LastResponseAt = _time.GetUtcNow() });
        JudgeCaps();
        _outage.Caps.ShouldBeEmpty();
    }

    [Fact]
    public void AStopOnAFamilysCapThatIsStillOpenIsNotEndedEarly()
    {
        var stopped = OpenOpusCap();
        _time.Advance(TimeSpan.FromHours(30));

        // A cut after the stop that alone would read it as stale: the stored login-change cut moves past the stop's last response (as an
        // account limit ended by another family's later turn moves it, through Look's PutLoginChanged), while the Opus cap stays open. Only
        // the open-cap guard holds the stop to the cap's end; without it the judge says the login changed and the Opus worker is resumed
        // into its own cap.
        _state.PutLoginChanged(_time.GetUtcNow());
        _outage.LoginChangedAt.ShouldBe(_time.GetUtcNow());
        _outage.CapOf("Opus", _time.GetUtcNow()).ShouldNotBeNull().Until.ShouldBe(CapWeek);
        _outage.LimitUntil.ShouldBeNull();

        _outage.EndedEarly(stopped, _time.GetUtcNow()).ShouldBeNull();
    }

    [Fact]
    public void AStopUnderAnotherAccountIsEndedEarlyAndNamesNeither()
    {
        _state.PutUsage(new UsageRow { Account = new AccountRow { Email = "b@example.com" }, ReadAt = Start });
        var stopped = CapStopped("op100000", Start.AddHours(-1), Start.AddMinutes(-5));
        _state.PutSession(stopped);

        _outage.EndedEarly(stopped, _time.GetUtcNow()).ShouldBe("the worker ran under another Claude account than the one signed in now");
    }

    [Fact]
    public void AStopOnAFamilysCapThatEndedAfterItsLastResponseIsEndedEarlyNamingTheCap()
    {
        var stopped = OpenOpusCap();
        EndOpusCapByATurn();

        _outage.EndedEarly(stopped, _time.GetUtcNow()).ShouldBe("the Opus cap that stopped it has ended");
    }

    [Fact]
    public void AStopAfterTheFamilysCapEndedOnANewLimitIsNotEndedEarly()
    {
        OpenOpusCap();
        EndOpusCapByATurn();

        // A worker that began before the cap ended, answered after it, then hit a new limit: the earlier cut does not make it stale.
        _time.Advance(TimeSpan.FromMinutes(10));
        var later = CapStopped("op300000", Start.AddHours(-1), _time.GetUtcNow());
        _time.Advance(TimeSpan.FromMinutes(1));

        _outage.EndedEarly(later, _time.GetUtcNow()).ShouldBeNull();
    }
}
