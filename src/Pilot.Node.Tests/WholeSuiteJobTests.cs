using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node refuses a <c>run</c> of a <c>dotnet test</c> over a whole project or solution with no <c>--filter</c> (pilot #895, #821), as
/// <c>leg plan</c> refuses such a check: the whole suite is CI's, on the PR. <c>--whole-suite "&lt;why&gt;"</c> is the way past, and the why
/// stays on the job row. The runner is never started here, so no accepted job runs: its row stays queued.
/// </summary>
public sealed class WholeSuiteJobTests : IDisposable
{
    private const string Unfiltered = "dotnet test Pilot.Node.Tests -c Release";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly ChangedGit _git = new();
    private readonly JobRunner _jobs;

    public WholeSuiteJobTests()
    {
        var plane = Path.Combine(_root, "plane");
        Directory.CreateDirectory(Path.Combine(plane, "src", "Pilot.Node.Tests"));
        File.WriteAllText(Path.Combine(plane, "src", "Pilot.Node.Tests", "FooTests.cs"), "");
        _jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System) { FreeMemory = () => null, Git = _git };
        _state.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = Path.Combine(_root, "tianwen"), Issue = 1, Branch = "flight/tia1", Worktree = plane, Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
        });
        _state.PutSession(new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "se1-tia1-parser", Kind = SessionKind.Background, Cwd = plane,
            Role = SessionRole.Worker, Flight = "TIA1", Leg = "parser", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle,
            SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private CommandResult Run(string command, string? why = null) =>
        _jobs.Run(new CommandRequest
        {
            Verb = Verbs.Run, Target = "session/a1b2c3d4", Who = "se1-tia1-parser",
            Args = [.. why is null ? [] : new[] { Verbs.WholeSuiteArg, why }, _root, "0", command],
        });

    /// <summary>
    /// A PR fixer's filtered test run takes the repo's Invariant guards, as a leg's check does: a fixer has no check for the node to
    /// widen, and #1534's pushed two 30 s waits that WaitBudgetTests refused in CI (DE1, 2026-12-01). A worker's run is left as asked.
    /// </summary>
    [Fact]
    public void AFixersFilteredTestRunTakesTheInvariantGuardsAndAWorkersIsLeftAsAsked()
    {
        _state.PutSession(new SessionRow
        {
            Id = "f1x2e3r4", SessionId = "f1x2e3r4-0000-4000-8000-000000000000", Name = "de1-fix-pilot-1534", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.Fixer, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
        const string filtered = "dotnet test Pilot.Node.Tests -c Release --filter FullyQualifiedName~McpTests";

        var fixerResult = _jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/f1x2e3r4", Who = "de1-fix-pilot-1534", Args = [_root, "0", filtered] });
        fixerResult.Ok.ShouldBeTrue();
        fixerResult.Way.ShouldNotBeNull().ShouldContain("Invariant");
        var workerResult = Run(filtered);
        workerResult.Ok.ShouldBeTrue();
        workerResult.Way.ShouldBeNull();

        var jobs = _state.Jobs();
        // Each also gets the reporting every test job gets (#964); only the fixer's takes the guards.
        jobs.Single(j => j.Owner == "f1x2e3r4").Command.ShouldBe(TestRunReporting.With(InvariantChecks.With(filtered), platform: false, wholeSuite: false));
        jobs.Single(j => j.Owner == "f1x2e3r4").Command.ShouldContain("Category=Invariant");
        jobs.Single(j => j.Owner == "a1b2c3d4").Command.ShouldBe(TestRunReporting.With(filtered, platform: false, wholeSuite: false));
    }

    [Fact]
    public void AnUnfilteredTestRunIsRefusedWithCheckScopesRefusalAndTheFilterOfTheFlightsChanges()
    {
        _git.Changed = "src/Pilot.Node/Foo.cs\nREADME.md\n";

        var result = Run(Unfiltered);

        var error = result.Error.ShouldNotBeNull();
        error.ShouldContain(CheckScope.Refusal(Unfiltered, "'FullyQualifiedName~FooTests'"));
        error.ShouldContain("--filter 'FullyQualifiedName~FooTests'");
        error.ShouldContain("pilot run --whole-suite \"<why>\"");
        _git.Calls.ShouldContain("diff --name-only main...HEAD");
        _state.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public void APlatformFilteredTestRunIsNotRefused()
    {
        // --filter-class is Microsoft.Testing.Platform's: the run's folder selects that runner (pilot #1132).
        File.WriteAllText(Path.Combine(_root, "global.json"), """{ "test": { "runner": "Microsoft.Testing.Platform" } }""");
        Run("dotnet test Pilot.Node.Tests -c Release --filter-class A.B").Ok.ShouldBeTrue();
        Run("dotnet test Pilot.Node.Tests -c Release --filter-not-trait Category=Slow").Ok.ShouldBeTrue();
    }

    [Fact]
    public void ARefusalWithNoFilterFoundStillSaysHowToFilter()
    {
        var error = Run("dotnet test src/Pilot.slnx -c Release --no-build").Error.ShouldNotBeNull();

        error.ShouldContain("name the test classes the leg touches");
        _state.Jobs().ShouldBeEmpty();
    }

    /// <summary>A flight's session can't approve its own whole suite: j4444 (PIL801's worker, 23 min on every test, 2026-11-10).</summary>
    [Fact]
    public void AWorkersOwnWholeSuiteWhyIsRefusedWhenItsLegWasNotPlannedForIt()
    {
        _state.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });

        var error = Run(Unfiltered, "step 4: the whole suite after my fix").Error.ShouldNotBeNull();

        error.ShouldContain("can't approve its own whole suite");
        error.ShouldContain($"{CheckScope.WholeSuiteKey}=<why>");
        _state.Jobs().ShouldBeEmpty();
    }

    private const string SuiteStep = "Through pilot run: the whole unit suite once, because the emitter changed (--whole-suite \"emitter change\")";

    private static LegRow Leg(string name, string doneWhen, params string[] steps) =>
        new() { Flight = "TIA1", Name = name, Order = 1, Goal = "g", DoneWhen = doneWhen, Checklist = [.. steps.Select(s => new CheckItem { Text = s })], State = LegState.Flying };

    [Fact]
    public void ALegPlannedWithAReasonBesideAFilteredCheckHasItsRunAccepted()
    {
        _state.PutLeg(Leg("parser", $"d\n{CheckScope.LegRunsMark}emitter change"));

        Run(Unfiltered, "emitter change").Error.ShouldBeNull();
        _state.Jobs().ShouldHaveSingleItem().WholeSuite.ShouldBe("emitter change");
    }

    /// <summary>DOT390's leg, stored with the step and no mark (#2143).</summary>
    [Fact]
    public void AStoredLegWithAStepNamingTheOptionAndNoMarkHasItsRunAccepted()
    {
        _state.PutLeg(Leg("parser", "d", SuiteStep));

        Run(Unfiltered, "emitter change").Error.ShouldBeNull();
        _state.Jobs().ShouldHaveSingleItem();
    }

    [Fact]
    public void AnotherLegOfTheFlightWithSuchAStepGivesThisOneNothing()
    {
        _state.PutLeg(Leg("parser", "d"));
        _state.PutLeg(Leg("emitter", $"d\n{CheckScope.LegRunsMark}emitter change", SuiteStep));

        Run(Unfiltered, "emitter change").Error.ShouldNotBeNull().ShouldContain("can't approve its own whole suite");
        _state.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public void TheSameRunWithAWholeSuiteWhyIsAcceptedAndTheWhyStaysOnTheJobRow()
    {
        // The worker's leg was planned with whole-suite=<why>, so its own run may take the whole suite.
        _state.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = $"d\n{CheckScope.WholeSuiteMark}the change renames a type every test uses", State = LegState.Flying });

        var result = Run(Unfiltered, "the change renames a type every test uses");

        result.Ok.ShouldBeTrue();
        var job = _state.Jobs().Single(j => j.Id == result.Made);
        job.WholeSuite.ShouldBe("the change renames a type every test uses");
        // Allowed, it leaves the Slow tests to CI's shards and says how it is getting on (#964).
        job.Command.ShouldBe(TestRunReporting.With(Unfiltered, platform: false, wholeSuite: true));
        job.Command.ShouldContain(TestRunReporting.NoSlow);
    }

    [Fact]
    public void AFilteredRunIsAcceptedWithNoWhy()
    {
        var result = Run($"{Unfiltered} --filter FullyQualifiedName~FooTests");

        result.Ok.ShouldBeTrue();
        _state.Jobs().Single(j => j.Id == result.Made).WholeSuite.ShouldBeNull();
    }

    [Fact]
    public void ARunThatIsNotADotnetTestIsAcceptedWithNoWhy()
    {
        Run("dotnet build Pilot.slnx -c Release").Ok.ShouldBeTrue();
    }

    private sealed class ChangedGit : IGit
    {
        public string Changed { get; set; } = "";

        public List<string> Calls { get; } = [];

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            Calls.Add(string.Join(' ', args));
            return Task.FromResult(args[0] == "diff" ? new GitRun(0, Changed, "") : new GitRun(0, "", ""));
        }
    }
}
