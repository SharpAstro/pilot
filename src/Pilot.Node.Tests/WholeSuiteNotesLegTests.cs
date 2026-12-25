using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1754: a review-notes leg is planned from the flight's last check with that leg's reasons. A last leg that ran the whole suite
/// (or built off CI's configuration) was planned with whole-suite=<why> or ci-differs=<why>; the copied check had no reason, plan-leg
/// refused it and notes-unmade rang (PIL1744c5). Each runs on the in-memory node and FakeRepoGit, no real process.
/// </summary>
public sealed class WholeSuiteNotesLegTests : ReviewTestsBase
{
    private const string Notes = "Checked.\n\n## Not blocking\n- rename `x` to `count`";
    private const string Why = "the change renames a type every test uses";
    private const string Differs = "the GUI project only builds Debug on this machine";
    private const string Whole = "dotnet test Stub.Tests";
    private const string Workflow = "name: ci\njobs:\n  build:\n    steps:\n    - run: dotnet build Stub.slnx -c Release\n";

    /// <summary>A stub test project in the plane, so plan-leg's path and filter guards accept the check, and optionally CI's workflow.</summary>
    private static void Stub(string plane, bool workflow)
    {
        Directory.CreateDirectory(Path.Combine(plane, "Stub.Tests"));
        File.WriteAllText(Path.Combine(plane, "Stub.slnx"), "<Solution />\n");
        File.WriteAllText(Path.Combine(plane, "Stub.Tests", "Stub.Tests.csproj"), "<Project />\n");
        File.WriteAllText(Path.Combine(plane, "Stub.Tests", "Cases.cs"), "public class CasesTests { [Xunit.Fact] public void A() { } }\n");
        if (workflow)
        {
            Directory.CreateDirectory(Path.Combine(plane, ".github", "workflows"));
            File.WriteAllText(Path.Combine(plane, ".github", "workflows", "dotnet.yml"), Workflow);
        }
    }

    /// <summary>A file the flight's leg commits before its PR opens (repo-relative), so the diff against the base names it; null commits nothing.</summary>
    private string? _changed;

    /// <summary>
    /// A flight whose only leg is planned with <paramref name="check"/> and <paramref name="mark"/> (one plan arg, such as a whole-suite or ci-differs reason),
    /// flown and passed with a note. <paramref name="beforeTheGuard"/> puts the leg straight into the state, as one planned before the guards existed;
    /// <paramref name="platform"/> makes the plane a Microsoft.Testing.Platform one; <paramref name="failingDiff"/> makes the flight's diff against its base fail once its PR is open.
    /// </summary>
    private async Task<(FlightRow Flight, StringWriter Error)> Reviewed(string issue, string? check, bool workflow, string? mark = null, bool beforeTheGuard = false, bool platform = false, bool failingDiff = false)
    {
        NodeAdvances();
        var error = new StringWriter();
        _legs.Error = error;
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", issue, "Flight " + issue)).Ok.ShouldBeTrue();
        var flight = _state.Flights().OrderByDescending(f => f.CreatedAt).First();
        Stub(flight.Worktree, workflow);
        if (platform)
        {
            File.WriteAllText(Path.Combine(flight.Worktree, "global.json"), """{ "test": { "runner": "Microsoft.Testing.Platform" } }""");
        }
        if (beforeTheGuard)
        {
            _state.PutLeg(new LegRow { Flight = flight.Code, Name = "parser", Order = 1, Goal = "Do it", DoneWhen = "It is done", Check = check, State = LegState.Planned, Checklist = [new CheckItem { Text = "The step" }] });
        }
        else
        {
            string[] plan = ["name=parser", "goal=Do it", "done-when=It is done", "item=The step", .. check is null ? [] : new[] { $"check={check}" }];
            (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", [.. plan, .. mark is null ? [] : new[] { mark }])).Error.ShouldBeNull();
        }
        await Fly(flight, "parser");
        if (_changed is { } changed)
        {
            var path = Path.Combine(flight.Worktree, changed);
            Directory.CreateDirectory(Path.GetDirectoryName(path).ShouldNotBeNull());
            File.WriteAllText(path, changed.EndsWith("Tests.cs", StringComparison.Ordinal)
                ? $"public class {Path.GetFileNameWithoutExtension(changed)} {{ [Xunit.Fact] public void B() {{ }} }}\n"
                : changed.EndsWith(".cs", StringComparison.Ordinal) ? "public class Changed { }\n" : "<Project />\n");
            Git(flight.Worktree, "add", ".");
            Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the flight's change");
        }
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        if (failingDiff)
        {
            _testGit.Intercept = (args, _) => args is ["diff", "--name-only", ..] ? new GitRun(128, "", "fatal: bad revision") : null;
        }
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", _notes)).Error.ShouldBeNull();
        return (F(flight.Code), error);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFilteredLastLegWithAReasonGivesItsReviewNotesLegTheReasonAndAFilteredCheck()
    {
        var (flight, error) = await Reviewed("10", "dotnet test Stub.Tests --filter FullyQualifiedName~CasesTests", workflow: false, mark: $"{CheckScope.WholeSuiteKey}={Why}");

        var leg = NotesLeg(flight.Code);
        CheckScope.WholeSuite(leg.Check.ShouldNotBeNull()).ShouldBeNull();
        leg.DoneWhen.ShouldContain(CheckScope.LegRunsMark + Why);
        leg.DoneWhen.ShouldNotContain(CheckScope.WholeSuiteMark);
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Theory]
    [InlineData("11", "dotnet test Stub.Tests --filter FullyQualifiedName~CasesTests")]
    [InlineData("12", null)]
    [Trait("Category", "Slow")]
    public async Task ANoteNamingTheOptionStillGetsItsReviewNotesLeg(string issue, string? check)
    {
        _notes = "Checked.\n\n## Not blocking\n- say in the README when `--whole-suite` is needed";
        var (flight, error) = await Reviewed(issue, check, workflow: false);

        var leg = NotesLeg(flight.Code);
        CheckScope.WholeSuiteReason(leg.DoneWhen).ShouldNotBeNull().ShouldSatisfyAllConditions(
            why => why.ShouldStartWith("only if a review note asks for such a run"),
            why => why.ShouldContain("R1.1"));
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    private string _notes = Notes;

    private LegRow NotesLeg(string code) => _state.Legs(code).Single(l => l.Name == LegCommander.ReviewNotesLeg);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWholeSuiteLastLegGetsItsReviewNotesLegWithTheSameCheckAndItsReason()
    {
        var (flight, error) = await Reviewed("1", Whole, workflow: false, mark: $"{CheckScope.WholeSuiteKey}={Why}");

        var leg = NotesLeg(flight.Code);
        leg.State.ShouldBeOneOf(LegState.Planned, LegState.Flying);
        leg.Check.ShouldBe(Whole);
        leg.DoneWhen.ShouldContain(CheckScope.WholeSuiteMark + Why);
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWholeSuiteLastLegWhoseDiffNamesATestedSourceGetsTheNarrowedCheckAndNoMark()
    {
        _changed = "Stub.Tests/FooTests.cs";
        var (flight, error) = await Reviewed("5", Whole, workflow: false, mark: $"{CheckScope.WholeSuiteKey}={Why}");

        var leg = NotesLeg(flight.Code);
        leg.Check.ShouldNotBeNull().ShouldContain("FullyQualifiedName~FooTests");
        CheckScope.WholeSuite(leg.Check).ShouldBeNull();
        leg.DoneWhen.ShouldNotContain(CheckScope.WholeSuiteMark);
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWholeSuiteLastLegWhoseDiffNamesNoTestedFileKeepsTheWholeSuiteWithItsReason()
    {
        _changed = "Directory.Packages.props";
        var (flight, error) = await Reviewed("6", Whole, workflow: false, mark: $"{CheckScope.WholeSuiteKey}={Why}");

        var leg = NotesLeg(flight.Code);
        leg.Check.ShouldNotBeNull().ShouldNotContain("--filter");
        leg.DoneWhen.ShouldContain(CheckScope.WholeSuiteMark + Why);
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWholeSuiteLastLegWhoseSuggestionIsAClassOfAnotherTestProjectKeepsTheWholeSuite()
    {
        // BarTests is in the plane, but in a project the check does not run, so the narrowed filter would run nothing.
        _changed = "Other.Tests/BarTests.cs";
        var (flight, error) = await Reviewed("7", Whole, workflow: false, mark: $"{CheckScope.WholeSuiteKey}={Why}");

        var leg = NotesLeg(flight.Code);
        leg.Check.ShouldNotBeNull().ShouldNotContain("--filter");
        leg.DoneWhen.ShouldContain(CheckScope.WholeSuiteMark + Why);
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheHoldsReplanPlansTheLegTheSameWayWhenItIsMissing()
    {
        var (flight, error) = await Reviewed("2", Whole, workflow: false, mark: $"{CheckScope.WholeSuiteKey}={Why}");
        // The leg goes missing with no owner's removal on record, so the hold's own look plans it again.
        _state.RemoveLeg(flight.Code, LegCommander.ReviewNotesLeg);

        // The hold's settle is the re-plan path: it plans the leg for notes no leg is doing (PlanOrRingForNotesAsync).
        (await _legs.SettleNodeHoldAsync(flight.Code, F(flight.Code).Holding.ShouldNotBeNull().Since, Ct)).ShouldBeFalse();

        var leg = _state.Legs(flight.Code).Single(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg));
        leg.State.ShouldBeOneOf(LegState.Planned, LegState.Flying);
        leg.DoneWhen.ShouldContain(CheckScope.WholeSuiteMark + Why);
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALastLegPlannedWithCiDiffersGetsItsReviewNotesLegWithTheMarkAndReasonCarried()
    {
        var (flight, error) = await Reviewed("3", "dotnet test Stub.Tests --filter FullyQualifiedName~CasesTests", workflow: true, mark: $"ci-differs={Differs}");

        var leg = NotesLeg(flight.Code);
        leg.State.ShouldBeOneOf(LegState.Planned, LegState.Flying);
        leg.DoneWhen.ShouldContain(CiShape.DiffersMark + Differs);
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegPlannedBeforeTheGuardWithNoMarkStillGetsAReviewNotesLegWithAReasonTheNodeWrites()
    {
        var (flight, error) = await Reviewed("4", Whole, workflow: false, beforeTheGuard: true);

        var leg = NotesLeg(flight.Code);
        leg.State.ShouldBeOneOf(LegState.Planned, LegState.Flying);
        leg.DoneWhen.ShouldContain(CheckScope.WholeSuiteMark);
        leg.DoneWhen.ShouldContain("parser");
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWholeSuiteLastLegOfAMicrosoftTestingPlatformPlaneKeepsTheWholeSuiteSinceItsRunnerTakesNoFilterOption()
    {
        _changed = "Stub.Tests/FooTests.cs";
        var (flight, error) = await Reviewed("8", Whole, workflow: false, mark: $"{CheckScope.WholeSuiteKey}={Why}", platform: true);

        var leg = NotesLeg(flight.Code);
        leg.Check.ShouldBe(Whole);
        leg.DoneWhen.ShouldContain(CheckScope.WholeSuiteMark + Why);
        error.ToString().ShouldBeEmpty();
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWholeSuiteLastLegWhoseDiffAgainstTheBaseFailsKeepsTheWholeSuiteWithItsReason()
    {
        _changed = "Stub.Tests/FooTests.cs";
        var (flight, error) = await Reviewed("9", Whole, workflow: false, mark: $"{CheckScope.WholeSuiteKey}={Why}", failingDiff: true);

        var leg = NotesLeg(flight.Code);
        leg.Check.ShouldBe(Whole);
        leg.DoneWhen.ShouldContain(CheckScope.WholeSuiteMark + Why);
        error.ToString().ShouldBeEmpty();
    }
}
