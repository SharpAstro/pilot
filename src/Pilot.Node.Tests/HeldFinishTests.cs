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

    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(25);

    private readonly GhBudget _budget;
    private readonly List<CommandRequest> _said = [];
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

    private async Task UntilAsync(Func<bool> done, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            clock.Elapsed.ShouldBeLessThan(Ceiling, what);
            await Task.Delay(10, Ct);
        }
    }

    // The watch's finish is detached: looks until the leg has left the held state it was in, or has been told.
    private async Task LookUntilAsync(Func<bool> done, string what) =>
        await UntilAsync(() =>
        {
            _watch.LookAsync(Ct).GetAwaiter().GetResult();
            return done();
        }, what);

    private async Task LetTheWatchRunAsync()
    {
        await _watch.LookAsync(Ct);
        // The run is detached; the watch counts it until it ends.
        await UntilAsync(() => _watch.ResumesInFlight == 0, "the watch's finish ended");
    }

    [Fact]
    public async Task AFinishRefusedOnlyByTheHeldBudgetIsAnsweredOkHeldAndTheLegStaysFlyingWithNoCard()
    {
        var render = await RenderFlying();
        var until = Hold(25);

        var result = await FinishAs(render.Worker!);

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

        var result = await FinishAs(render.Worker!);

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
        (await FinishAs(render.Worker!)).Ok.ShouldBeTrue();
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
        await LetTheWatchRunAsync();

        L("render").State.ShouldBe(LegState.Done);
        L("render").Report.ShouldBe("render in");
        L("render").HeldFinish.ShouldBeNull();
    }

    [Fact]
    public async Task AFinishRefusedByTheLimitAgainIsHeldAgainAtTheNewResetAndSaysNothing()
    {
        var render = await RenderFlying();
        Hold(25);
        (await FinishAs(render.Worker!)).Ok.ShouldBeTrue();

        // The pause is over by the budget's word, but GitHub refuses the armed read again with a later reset.
        _clock.Advance(TimeSpan.FromMinutes(26));
        _budget.HeldUntil().ShouldBeNull();
        // GitHub refuses the read again, in words with no reset: held the unknown reset out from now.
        _github.PrFails = "gh could not read tianwen's PR: GraphQL: API rate limit already exceeded";
        var again = _clock.GetUtcNow() + GhBudget.UnknownReset;
        await _watch.LookAsync(Ct);
        await UntilAsync(() => _watch.ResumesInFlight == 0, "the watch's finish ended");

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
        (await FinishAs(render.Worker!)).Ok.ShouldBeTrue();

        _clock.Advance(TimeSpan.FromMinutes(26));
        _github.ArmedUnknown = false;
        // Now the finish is refused for a cause of its own: a step of the leg is not ticked.
        var open = L("render");
        _state.PutLeg(open with { Checklist = [.. open.Checklist.Select((item, n) => n == 0 ? item with { Done = false } : item)] });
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
        (await FinishAs(render.Worker!)).Ok.ShouldBeTrue();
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
        Id = leg.WorkerJob!,
        SessionId = leg.WorkerJob! + "-0000-4000-8000-000000000000",
        Name = leg.Worker!,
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
