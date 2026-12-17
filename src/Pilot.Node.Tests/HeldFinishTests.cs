using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A worker's <c>leg finish done</c> that only GitHub's pause refused is held by the node, which runs that same finish itself once the pause
/// is over (pilot #1414: PIL1410 slept 8.5 h and DIR329 10.5 h on a wait the worker scheduled itself). In memory: the commander's shifted
/// clock, its own <see cref="GhBudget"/>, the in-memory git and GitHub, no process.
/// </summary>
public sealed class HeldFinishTests : LegCommanderTestsBase
{
    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string PrUrl = "https://github.com/x/tianwen/pull/63";

    private readonly GhBudget _budget;
    private readonly List<CommandRequest> _said = [];
    private int _finishRuns;
    private readonly LegWatch _watch;

    public HeldFinishTests()
    {
        _legs.Models = new RoleModels(null);
        _budget = new GhBudget(_clock);
        _legs.GhBudget = _budget;
        _watch = new LegWatch(_state, (command, token) =>
        {
            if (command.Verb == Verbs.Say)
            {
                lock (_said)
                {
                    _said.Add(command);
                }
                return Task.FromResult(_state.Complete(command, null));
            }
            if (command.Verb == Verbs.FinishLeg)
            {
                Interlocked.Increment(ref _finishRuns);
            }
            return _legs.RunAsync(command, token);
        }, _clock)
        {
            GhBudget = _budget,
        };
    }

    // PIL1410's: the parser leg done with its PR #63 open and reviewed at an older head, and the render leg flying with its steps ticked.
    private async Task<LegRow> RenderFlying()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        (await Leg(Verbs.StartLeg, "flight/TIA1/render")).Ok.ShouldBeTrue();
        if (L("render").State == LegState.Planned)
        {
            (await Leg(Verbs.ValidateLeg, "flight/TIA1/render", "go")).Ok.ShouldBeTrue();
        }
        L("render").State.ShouldBe(LegState.Flying);
        _state.PutFlight(_state.Flights().Single() with
        {
            PullRequest = 63, PullRequestUrl = PrUrl,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", ReviewedHead = PrHead, StartedAt = DateTimeOffset.UtcNow },
        });
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: PrHead, url: PrUrl);
        var render = L("render");
        _state.PutLeg(render with
        {
            Checklist = [.. render.Checklist.Select(i => i with { Done = true })],
            Worker = render.Worker ?? "du1-tia1-render",
            WorkerJob = render.WorkerJob ?? "job00002",
        });
        return L("render");
    }

    private async Task<CommandResult> FinishAs(string who, string report = "render in") =>
        await _legs.RunAsync(new CommandRequest { Verb = Verbs.FinishLeg, Target = "flight/TIA1/render", Args = ["done", report], Who = who }, Ct);

    // The budget holds `minutes` from now, as GitHub's refusal of the armed read makes it.
    private DateTimeOffset Hold(int minutes)
    {
        var until = _clock.GetUtcNow().AddMinutes(minutes);
        _budget.Refused(until);
        _github.ArmedUnknown = true;
        return until;
    }

    private static string Date(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + "Z";

    private async Task LetTheWatchRunAsync()
    {
        await _watch.LookAsync(Ct);
        // The run is detached; the watch hands back its end.
        await _watch.WhenHeldFinishesEndAsync();
    }

    [Fact]
    public async Task AFinishRefusedOnlyByTheHeldBudgetIsAnsweredOkHeldAndTheLegStaysFlyingWithNoCard()
    {
        var render = await RenderFlying();
        var until = Hold(25);

        var result = await FinishAs(render.Worker.ShouldNotBeNull());

        result.Ok.ShouldBeTrue();
        var said = result.Made.ShouldNotBeNull();
        said.ShouldStartWith($"held until {Date(until)} (in 25 min)");
        said.ShouldContain("schedule nothing and end your turn");
        var held = L("render").HeldFinish.ShouldNotBeNull();
        held.By.ShouldBe(render.Worker);
        held.Report.ShouldBe("render in");
        held.Until.ShouldBe(until);
        L("render").State.ShouldBe(LegState.Flying);
        _state.Cards(openOnly: true).ShouldBeEmpty();
        FlightWaiting.LegState(L("render")).ShouldStartWith("finish held until");
    }

    [Fact]
    public async Task TheLimitsWordsWithNoResetAreHeldTheUnknownResetOut()
    {
        var render = await RenderFlying();
        // DIR329's: a read that failed in words only, with the budget not holding.
        _github.PrFails = "gh could not read tianwen's PR: GraphQL: API rate limit already exceeded";
        var now = _clock.GetUtcNow();

        var result = await FinishAs(render.Worker.ShouldNotBeNull());

        result.Ok.ShouldBeTrue();
        var until = now + GhBudget.UnknownReset;
        L("render").HeldFinish.ShouldNotBeNull().Until.ShouldBe(until, TimeSpan.FromSeconds(30));
        result.Made.ShouldNotBeNull().ShouldContain("held until");
        L("render").State.ShouldBe(LegState.Flying);
    }

    [Fact]
    public async Task ACallerThatIsNotTheLegsWorkerKeepsTheRateLimitedRefusal()
    {
        await RenderFlying();
        Hold(25);

        var result = await FinishAs("someone-else");

        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.RateLimited);
        L("render").HeldFinish.ShouldBeNull();
    }

    [Fact]
    public async Task TheWatchRunsNothingBeforeTheResetOrWhileTheBudgetHoldsAndOnceAfterItTheNodeFinishesWithTheWorkersReport()
    {
        var render = await RenderFlying();
        var until = Hold(25);
        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();
        _checks.Runs.Clear();

        // Before the reset: nothing runs.
        _clock.Advance(TimeSpan.FromMinutes(10));
        await LetTheWatchRunAsync();
        L("render").State.ShouldBe(LegState.Flying);
        _checks.Runs.ShouldBeEmpty();
        L("render").HeldFinish.ShouldNotBeNull();

        // Past the reset but with the budget still holding (GitHub said more): nothing runs.
        _clock.Advance(TimeSpan.FromMinutes(16));
        _clock.GetUtcNow().ShouldBeGreaterThan(until);
        _budget.Refused(_clock.GetUtcNow().AddMinutes(5));
        await LetTheWatchRunAsync();
        L("render").State.ShouldBe(LegState.Flying);
        _checks.Runs.ShouldBeEmpty();

        // The pause over: the node runs the same finish once, and the leg is done with the worker's report.
        _clock.Advance(TimeSpan.FromMinutes(6));
        _budget.HeldUntil().ShouldBeNull();
        _github.ArmedUnknown = false;
        // Three looks in a row while the hold is still on the leg and none has been awaited: only the first may start the finish.
        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);
        await _watch.WhenHeldFinishesEndAsync();

        L("render").State.ShouldBe(LegState.Done);
        L("render").Report.ShouldBe("render in");
        L("render").HeldFinish.ShouldBeNull();
        _finishRuns.ShouldBe(1);

        // Once: later looks run no second finish and tell the worker nothing.
        foreach (var _ in Enumerable.Range(0, 3))
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            await LetTheWatchRunAsync();
        }
        _finishRuns.ShouldBe(1);
        lock (_said)
        {
            _said.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task ABudgetGitHubFreesBeforeTheNamedResetRunsTheHeldFinishAtTheNextLook()
    {
        // TIA2581/review-notes-2 (2026-12-01): held until the next hour's reset, 11:05, while the node's hold ended at 10:01 with 4,685 points left.
        var render = await RenderFlying();
        Hold(5);
        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();
        _state.PutLeg(L("render") with { HeldFinish = L("render").HeldFinish.ShouldNotBeNull() with { Until = _clock.GetUtcNow().AddMinutes(65) } });

        // The hold ends by its time with nobody reading GitHub: the finish keeps to its time.
        _clock.Advance(TimeSpan.FromMinutes(6));
        _github.ArmedUnknown = false;
        await LetTheWatchRunAsync();
        L("render").State.ShouldBe(LegState.Flying);
        _finishRuns.ShouldBe(0);

        // GitHub says points are left: the next look runs it, an hour early.
        _budget.Observe(4685, 5000, _clock.GetUtcNow().AddMinutes(59));
        await LetTheWatchRunAsync();
        L("render").State.ShouldBe(LegState.Done);
        _finishRuns.ShouldBe(1);
    }

    // A watch whose run delegate answers the finish as the test says first, then lets the commander answer.
    private LegWatch WatchAnswering(Func<CommandRequest, CommandResult?> first)
    {
        var watch = new LegWatch(_state, (command, token) =>
        {
            if (command.Verb == Verbs.FinishLeg && first(command) is { } answer)
            {
                return Task.FromResult(answer);
            }
            if (command.Verb == Verbs.Say)
            {
                lock (_said)
                {
                    _said.Add(command);
                }
                return Task.FromResult(_state.Complete(command, null));
            }
            return _legs.RunAsync(command, token);
        }, _clock)
        {
            GhBudget = _budget,
        };
        return watch;
    }

    [Fact]
    public async Task AFinishRefusedAsBusyKeepsTheHoldSaysNothingAndIsTriedAtTheNextLook()
    {
        var render = await RenderFlying();
        Hold(25);
        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();
        _clock.Advance(TimeSpan.FromMinutes(26));
        _github.ArmedUnknown = false;
        var tries = 0;
        var watch = WatchAnswering(c => ++tries == 1 ? _state.Complete(c, "flight TIA1 has calls out", RefusalWays.Busy) : null);

        await watch.LookAsync(Ct);
        await watch.WhenHeldFinishesEndAsync();

        L("render").State.ShouldBe(LegState.Flying);
        L("render").HeldFinish.ShouldNotBeNull();
        tries.ShouldBe(1);
        lock (_said)
        {
            _said.ShouldBeEmpty();
        }

        await watch.LookAsync(Ct);
        await watch.WhenHeldFinishesEndAsync();

        tries.ShouldBe(2);
        L("render").State.ShouldBe(LegState.Done);
    }

    /// <summary>#1934: a held finish that meets an outage stays held, nothing said and no card, and runs at the first look GitHub answers.</summary>
    [Fact]
    public async Task AFinishRefusedAsGitHubIsUnreachableKeepsTheHoldSaysNothingAndIsTriedAtTheNextLook()
    {
        var render = await RenderFlying();
        Hold(25);
        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();
        _clock.Advance(TimeSpan.FromMinutes(26));
        _github.ArmedUnknown = false;
        var held = L("render").HeldFinish.ShouldNotBeNull();
        var tries = 0;
        var watch = WatchAnswering(c => ++tries <= 2 ? _state.Complete(c, "error connecting to api.github.com: GitHub cannot be reached, and the node asks again", RefusalWays.Unreachable) : null);

        for (var look = 1; look <= 2; look++)
        {
            await watch.LookAsync(Ct);
            await watch.WhenHeldFinishesEndAsync();

            tries.ShouldBe(look);
            L("render").State.ShouldBe(LegState.Flying);
            L("render").HeldFinish.ShouldBe(held);
            _state.Cards(openOnly: true).ShouldBeEmpty();
            lock (_said)
            {
                _said.ShouldBeEmpty();
            }
        }

        await watch.LookAsync(Ct);
        await watch.WhenHeldFinishesEndAsync();

        tries.ShouldBe(3);
        L("render").State.ShouldBe(LegState.Done);
    }

    [Fact]
    public async Task ARateLimitedRefusalTheCommandDidNotHoldIsHeldAgainByTheWatchAtTheNewReset()
    {
        var render = await RenderFlying();
        Hold(25);
        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();
        _clock.Advance(TimeSpan.FromMinutes(26));
        _github.ArmedUnknown = false;
        var reset = _clock.GetUtcNow().AddMinutes(40);
        var watch = WatchAnswering(c => _state.Complete(c, "gh could not read tianwen's PR: API rate limit already exceeded", RefusalWays.RateLimited, rateLimitResetAt: reset));

        await watch.LookAsync(Ct);
        await watch.WhenHeldFinishesEndAsync();

        L("render").State.ShouldBe(LegState.Flying);
        L("render").HeldFinish.ShouldNotBeNull().Until.ShouldBe(reset);
        _state.Cards(openOnly: true).ShouldBeEmpty();
        lock (_said)
        {
            _said.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AHeldFinishIsNoLegEndSoNothingAdvancesAndTheStatusLineCarriesTheDate()
    {
        var render = await RenderFlying();
        var until = Hold(25);
        var flightBefore = _state.Flights().Single();
        _checks.Runs.Clear();

        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();

        // Nothing advances: the flight stays as it was (no state change, no review round, no PR change), no check ran, no card rang.
        var flightAfter = _state.Flights().Single();
        flightAfter.State.ShouldBe(flightBefore.State);
        flightAfter.Review.ShouldBe(flightBefore.Review);
        flightAfter.PullRequest.ShouldBe(flightBefore.PullRequest);
        flightAfter.ReviewRounds.ShouldBe(flightBefore.ReviewRounds);
        _checks.Runs.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldBeEmpty();
        L("parser").State.ShouldBe(LegState.Done);
        L("render").State.ShouldBe(LegState.Flying);
        FlightWaiting.LegState(L("render")).ShouldBe($"finish held until {until.ToLocalTime():yyyy-MM-dd HH:mm}");
    }

    [Fact]
    public void ALegWaitsWakeTimeIsNotWrittenToTheStore()
    {
        var wait = new LegWait { Path = "x", Since = DateTimeOffset.UnixEpoch };

        System.Text.Json.JsonSerializer.Serialize(wait).ToLowerInvariant().ShouldNotContain("wakeat");
    }

    [Fact]
    public async Task AFinishRefusedByTheLimitAgainIsHeldAgainAtTheNewResetAndSaysNothing()
    {
        var render = await RenderFlying();
        Hold(25);
        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();

        // The pause is over by the budget's word, but GitHub refuses the armed read again with a later reset.
        _clock.Advance(TimeSpan.FromMinutes(26));
        _budget.HeldUntil().ShouldBeNull();
        // GitHub refuses the read again, in words with no reset: held the unknown reset out from now.
        _github.PrFails = "gh could not read tianwen's PR: GraphQL: API rate limit already exceeded";
        var again = _clock.GetUtcNow() + GhBudget.UnknownReset;
        await LetTheWatchRunAsync();

        L("render").State.ShouldBe(LegState.Flying);
        L("render").HeldFinish.ShouldNotBeNull().Until.ShouldBe(again, TimeSpan.FromSeconds(30));
        _state.Cards(openOnly: true).ShouldBeEmpty();
        lock (_said)
        {
            _said.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AFinishRefusedForAnotherCauseClearsTheHoldAndTellsTheWorkerOnce()
    {
        var render = await RenderFlying();
        Hold(25);
        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();

        _clock.Advance(TimeSpan.FromMinutes(26));
        _github.ArmedUnknown = false;
        // Now the finish is refused for a cause of its own: a step added meanwhile is not ticked.
        var open = L("render");
        _state.PutLeg(open with { Checklist = [.. open.Checklist, new CheckItem { Text = "Tick the late step" }] });
        await LetTheWatchRunAsync();

        L("render").State.ShouldBe(LegState.Flying);
        L("render").HeldFinish.ShouldBeNull();
        CommandRequest[] told;
        lock (_said)
        {
            told = [.. _said];
        }
        var said = told.Single();
        said.Args.ShouldNotBeNull().Single().ShouldContain("was refused");
        said.Args.Single().ShouldNotContain("node restarted");

        await LetTheWatchRunAsync();
        lock (_said)
        {
            _said.Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task AWorkerIdleOnAHeldFinishIsNotNudged()
    {
        var render = await RenderFlying();
        Hold(25);
        (await FinishAs(render.Worker.ShouldNotBeNull())).Ok.ShouldBeTrue();
        var session = Idle(render);
        _state.PutSession(session);

        foreach (var _ in Enumerable.Range(0, 5))
        {
            _clock.Advance(TimeSpan.FromMinutes(4));
            await _watch.LookAsync(Ct);
        }

        lock (_said)
        {
            _said.ShouldBeEmpty();
        }
        _state.Cards(openOnly: true).ShouldBeEmpty();
        _watch.WaitsOnOwnWork(L("render"), session).ShouldBe(LegWatch.OwnWait.HeldFinish);
    }

    [Fact]
    public async Task PausedRefusalAndTheBudgetsHeldAnswerCarryTheDate()
    {
        await RenderFlying();
        var until = Hold(25);

        var result = await FinishAs("someone-else");

        result.Error.ShouldNotBeNull().ShouldContain($"until {Date(until)}");
        var held = _budget.Holds(["pr", "view"]).ShouldNotBeNull();
        held.ShouldContain($"until {Date(until)}");
    }

    private SessionRow Idle(LegRow leg) => new()
    {
        Id = leg.WorkerJob.ShouldNotBeNull(),
        SessionId = leg.WorkerJob.ShouldNotBeNull() + "-0000-4000-8000-000000000000",
        Name = leg.Worker.ShouldNotBeNull(),
        Kind = SessionKind.Background,
        Cwd = "/work/tia1",
        Role = SessionRole.Worker,
        Flight = "TIA1",
        Leg = leg.Name,
        ContextTokens = 0,
        ContextWindow = 200_000,
        State = SessionState.Idle,
        SpendWeighted = 0,
        LastResponseAt = _clock.GetUtcNow(),
        StartedAt = _clock.GetUtcNow(),
    };
}
