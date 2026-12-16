using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A leg waits on a file or a time without a job (<c>pilot leg wait</c>): its worker ends its turn, and the node's watch wakes it
/// once when the file exists or the time comes, rings when a file wait runs past its --until, and does not nudge a worker idle on
/// a leg that waits. Real git repo and commanders, fake time, workers and a temp file.
/// </summary>
public sealed class LegWaitTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 10, 26, 9, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ManualTime _time = new(Start);
    private readonly SeededRepos _repos;
    private readonly NodeState _state;
    private readonly FakeWorkers _workers = new();
    private readonly LegCommander _legs;
    private readonly LegWatch _watch;
    private readonly List<CommandRequest> _said = [];

    public LegWaitTests()
    {
        _repos = new SeededRepos(_root);
        _repos.Seed("tianwen");
        _state = new NodeState(new InMemoryJournal(), _time);
        var git = _repos.Git;
        var flights = new FlightCommander(_state, _repos.Planes(), _time);
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        _legs = new LegCommander(_state, _workers, new FakeChecks(), new FakeGitHub(), git, _repos.Planes(), flights, options, _time);
        _watch = new LegWatch(_state, Run, _time);
        flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct).GetAwaiter().GetResult().Ok.ShouldBeTrue();
        Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse", "done-when=It parses").GetAwaiter().GetResult().Ok.ShouldBeTrue();
        Leg(Verbs.StartLeg, "flight/TIA1/parser").GetAwaiter().GetResult().Ok.ShouldBeTrue();
        // The worker is launched after the command answers; a loaded machine records it much later.
        var clock = Stopwatch.StartNew();
        while (_legs.Starting("TIA1") && clock.Elapsed < TimeSpan.FromSeconds(120)) // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        {
            Thread.Sleep(10);
        }
    }

    private string Repo => Path.Combine(_root, "tianwen");

    private string Flag => Path.Combine(_root, "done.flag");

    public void Dispose() => _repos.Dispose();

    private Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken)
    {
        _said.Add(command);
        return Task.FromResult(_state.Complete(command, null));
    }

    private Task<CommandResult> Leg(string verb, string target, params string[] args) =>
        _legs.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "tests" }, Ct);

    private LegRow Parser => _state.Legs("TIA1").Single(l => l.Name == "parser");

    private CardRow[] Open() => _state.Cards(openOnly: true);

    private CardRow[] Late() => Open().Where(c => c.Kind == LegCommander.WaitLateKind).ToArray();

    private void Idle() =>
        _state.PutSession(new SessionRow
        {
            Id = Parser.WorkerJob.ShouldNotBeNull(),
            SessionId = Parser.WorkerJob + "-0000-4000-8000-000000000000",
            Name = Parser.Worker.ShouldNotBeNull(),
            Kind = SessionKind.Background,
            Cwd = "/work/tia1",
            Role = SessionRole.Worker,
            Flight = "TIA1",
            Leg = "parser",
            ContextTokens = 0,
            ContextWindow = 200_000,
            State = SessionState.Idle,
            SpendWeighted = 0,
            LastResponseAt = Start,
            StartedAt = Start,
        });

    [Fact]
    public async Task AFileWaitWakesTheWorkerExactlyOnceWhenTheFileAppearsAndNotBefore()
    {
        var result = await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"path={Flag}", "the", "render", "to", "land");
        result.Ok.ShouldBeTrue();
        result.Made.ShouldNotBeNull().ShouldContain("end your turn");
        Parser.Wait.ShouldNotBeNull().Why.ShouldBe("the render to land");
        FlightWaiting.LegState(Parser).ShouldStartWith($"waiting for {Flag}, or until ");

        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();
        Parser.Wait.ShouldNotBeNull();

        await File.WriteAllTextAsync(Flag, "x", Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);

        var say = _said.ShouldHaveSingleItem();
        (say.Verb, say.Target).ShouldBe((Verbs.Say, $"session/{Parser.WorkerJob}"));
        say.Args[0].ShouldContain(Flag);
        say.Args[0].ShouldContain("the render to land");
        Parser.Wait.ShouldBeNull();
        FlightWaiting.LegState(Parser).ShouldBe("flying");

        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AWaitOnATimeAloneWakesTheWorkerAtTheTime()
    {
        var at = Start.AddMinutes(30);
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"until={at:o}")).Ok.ShouldBeTrue();
        FlightWaiting.LegState(Parser).ShouldStartWith("waiting until ");

        _time.Advance(TimeSpan.FromMinutes(29));
        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _said.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Say);
        Parser.Wait.ShouldBeNull();

        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFileWaitPastItsUntilWakesTheWorkerOnceSayingTheFileHasNotCome()
    {
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"path={Flag}", $"until={Start.AddMinutes(10):o}")).Ok.ShouldBeTrue();

        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        await _watch.LookAsync(Ct);

        var say = _said.ShouldHaveSingleItem();
        say.Args[0].ShouldContain("the time you gave");
        say.Args[0].ShouldContain($"`{Flag}` has not come");
        Late().ShouldBeEmpty();
        Parser.Wait.ShouldBeNull();
    }

    [Fact]
    public async Task AFileThatComesBeforeItsUntilWakesTheWorkerAsBefore()
    {
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"path={Flag}", $"until={Start.AddMinutes(10):o}")).Ok.ShouldBeTrue();
        await File.WriteAllTextAsync(Flag, "x", Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);

        _said.ShouldHaveSingleItem().Args[0].ShouldContain("now exists");
        Late().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFileWaitWithNoUntilWakesTheWorkerTwoHoursAfterItBegan()
    {
        var result = await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"path={Flag}");
        Parser.Wait.ShouldNotBeNull().Until.ShouldBe(Start.AddHours(2));
        result.Made.ShouldNotBeNull().ShouldContain($"or when {Flag} appears, whichever is first");

        _time.Advance(TimeSpan.FromMinutes(119));
        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _said.ShouldHaveSingleItem().Args[0].ShouldContain("has not come");
    }

    [Fact]
    public async Task AStoredFileWaitWithNoUntilIsReadAsSincePlusTwoHours()
    {
        _state.PutLeg(Parser with { Wait = new LegWait { Path = Flag, Since = Start } });

        _time.Advance(TimeSpan.FromMinutes(119));
        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(2));
        await _watch.LookAsync(Ct);
        _said.ShouldHaveSingleItem();
        Parser.Wait.ShouldBeNull();
    }

    [Fact]
    public async Task AnUntilMoreThanADayOutIsRefusedNamingTheDateItRead()
    {
        var far = Start.AddHours(25);
        var result = await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"until={far:o}");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain(far.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        result.Error.ShouldContain("25 h 0 min out");
        Parser.Wait.ShouldBeNull();

        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"until={Start.AddHours(23):o}")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task TheAnswerToAWaitNamesTheWakeAsADateAndHowFarOut()
    {
        var result = await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"until={Start.AddMinutes(90):o}");

        result.Made.ShouldNotBeNull().ShouldContain($"{Start.AddMinutes(90).ToLocalTime():yyyy-MM-dd HH:mm} local, in 1 h 30 min");
    }

    [Fact]
    public async Task AWaitOverWhoseWorkerCannotBeWokenRingsSayingNothingElseWakesTheLeg()
    {
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"until={Start.AddMinutes(10):o}")).Ok.ShouldBeTrue();
        var failing = new LegWatch(_state, (c, _) => Task.FromResult(new CommandResult { Verb = c.Verb, Target = c.Target, Who = "tests", Seq = 0, Ok = false, Error = "no session" }), _time);

        _time.Advance(TimeSpan.FromMinutes(11));
        await failing.LookAsync(Ct);

        Open().Single(c => c.Title.Contains("cannot be woken")).Detail.ShouldNotBeNull().ShouldContain("nothing else will wake the leg");
    }

    [Fact]
    public async Task AnIdleWorkerWhoseLongWaitEndsIsWokenOnceAndNotNudgedOnTopOfIt()
    {
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"path={Flag}")).Ok.ShouldBeTrue();
        Idle();
        _time.Advance(TimeSpan.FromMinutes(10));
        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();

        await File.WriteAllTextAsync(Flag, "x", Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _said.ShouldHaveSingleItem();
        Open().Concat(_state.Cards()).Where(c => c.Kind == "worker-nudged").ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(1));
        await _watch.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        _state.Cards().Where(c => c.Kind == "worker-nudged").ShouldBeEmpty();
    }

    [Fact]
    public async Task AnIdleWorkerOnALegThatWaitsIsNotNudgedOrRungFor()
    {
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"path={Flag}")).Ok.ShouldBeTrue();
        Idle();

        foreach (var _ in Enumerable.Range(0, 6))
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await _watch.LookAsync(Ct);
        }

        _said.ShouldBeEmpty();
        Open().ShouldBeEmpty();
    }

    [Fact]
    public async Task AWaitIsRefusedWithoutAFileOrATimeOrWithATimePastOrOnALegNotFlying()
    {
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser")).Error.ShouldNotBeNull().ShouldContain("needs a file");
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"until={Start.AddMinutes(-1):o}")).Error.ShouldNotBeNull().ShouldContain("in the past");
        Parser.Wait.ShouldBeNull();

        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=render", "goal=Draw", "done-when=It draws")).Ok.ShouldBeTrue();
        (await Leg(Verbs.WaitLeg, "flight/TIA1/render", $"path={Flag}")).Error.ShouldNotBeNull().ShouldContain("not flying");
    }

    [Fact]
    public async Task AWaitOnALegWithAHeldFinishIsRefusedSayingWhenTheNodeFinishesIt()
    {
        var until = Start.AddSeconds(20);
        _state.PutLeg(Parser with { HeldFinish = new HeldFinish { By = "w", Report = "in", Since = Start, Until = until } });

        var result = await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"path={Flag}");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("the node finishes");
        result.Error.ShouldContain(until.UtcDateTime.ToString("yyyy-MM-dd HH:mm") + "Z");
        Parser.Wait.ShouldBeNull();
    }

    [Fact]
    public async Task AWakeThatAdmissionHoldsKeepsTheWaitUntilALaterLookIsLetGo()
    {
        // #1211: a waiting leg holds no repo, so its wake takes its turn. While admission says wait, the worker is not woken and the wait stays.
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"until={Start.AddHours(1):o}")).Ok.ShouldBeTrue();
        var held = true;
        _watch.WakeWaits = (_, _) => held;
        _time.Advance(TimeSpan.FromHours(2));

        await _watch.LookAsync(Ct);
        _said.ShouldBeEmpty();
        Parser.Wait.ShouldNotBeNull();

        held = false;
        await _watch.LookAsync(Ct);
        _said.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Say);
        Parser.Wait.ShouldBeNull();
    }

    [Fact]
    public async Task AGoAroundClearsTheWait()
    {
        (await Leg(Verbs.WaitLeg, "flight/TIA1/parser", $"path={Flag}")).Ok.ShouldBeTrue();

        (await Leg(Verbs.GoAround, "flight/TIA1/parser", "start", "over")).Ok.ShouldBeTrue();

        Parser.Wait.ShouldBeNull();
    }
}
