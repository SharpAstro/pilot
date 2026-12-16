using Pilot.Node.Flights;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The node widens a leg's filtered check at plan, so the stored check is the one that runs, and again at finish for a leg planned before.</summary>
public sealed class InvariantCheckLegTests : LegCommanderTestsBase
{
    private const string Widened = "dotnet test Tianwen.slnx --filter '(FullyQualifiedName~Foo)|Category=Invariant'";

    private async Task Create() =>
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlannedFilteredCheckIsStoredWidenedAndRerunSoOnFinish()
    {
        await Create();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse", "done-when=It parses", "check=dotnet test Tianwen.slnx --filter FullyQualifiedName~Foo")).Ok.ShouldBeTrue();
        L("parser").Check.ShouldBe(Widened);

        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok")).Ok.ShouldBeTrue();
        _checks.Runs.Single().Command.ShouldBe(Widened);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedChecksRoundsFinishRunsTheTestsTheFailedRunNamedAndKeepsThemOnTheLeg()
    {
        // #1168: the fix round's finish runs what the PR's failed run named, so it does not finish while one of them fails.
        await Create();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse", "done-when=It parses", "check=dotnet test Tianwen.slnx --filter FullyQualifiedName~Foo")).Ok.ShouldBeTrue();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        _state.UpdateFlight("TIA1", f => f with { FailedTests = ["Tianwen.Lib.Tests.ParserTests.ItParses"] });

        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok")).Ok.ShouldBeTrue();

        const string named = "dotnet test Tianwen.slnx --filter '((FullyQualifiedName~Foo)|Category=Invariant)|FullyQualifiedName~Tianwen.Lib.Tests.ParserTests.ItParses'";
        _checks.Runs.Single().Command.ShouldBe(named);
        L("parser").Check.ShouldBe(named);
        _state.Flights().Single(f => f.Code == "TIA1").FailedTests.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedTestAnotherProjectDefinesIsNotPutOnTheChecksFilterAndTheFlightsFailedTestsIsCleared()
    {
        // #1767: the test's namespace names Tianwen.Lib.Tests but Tianwen.Corpus.Tests defines it, so the check must not gain a term that matches nothing.
        await Create();
        var plane = _state.Flights().Single(f => f.Code == "TIA1").Worktree;
        Directory.CreateDirectory(Path.Combine(plane, "Lib"));
        File.WriteAllText(Path.Combine(plane, "Lib", "Tianwen.Lib.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "Lib", "FooTests.cs"), "namespace Tianwen.Lib.Tests;\r\npublic class FooTests { [Fact] public void AFoo() { } }\r\n");
        Directory.CreateDirectory(Path.Combine(plane, "Corpus"));
        File.WriteAllText(Path.Combine(plane, "Corpus", "Tianwen.Corpus.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "Corpus", "ParserTests.cs"), "namespace Tianwen.Lib.Tests;\npublic class ParserTests { [Fact] public void ItParses() { } }\n");
        Git(plane, "add", ".");
        Commit(plane, "the plane holds the test projects");
        const string check = "dotnet test Lib/Tianwen.Lib.Tests.csproj --filter FullyQualifiedName~Foo";
        var planned = await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse", "done-when=It parses", "check=" + check);
        planned.Ok.ShouldBeTrue(planned.Error);
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        _state.UpdateFlight("TIA1", f => f with { FailedTests = ["Tianwen.Lib.Tests.ParserTests.ItParses"] });

        var finished = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok");
        if (!finished.Ok) { throw new Xunit.Sdk.XunitException("finish refused: " + finished.Error); }

        const string widened = "dotnet test Lib/Tianwen.Lib.Tests.csproj --filter '(FullyQualifiedName~Foo)|Category=Invariant'";
        _checks.Runs.Single().Command.ShouldBe(widened);
        L("parser").Check.ShouldBe(widened);
        _state.Flights().Single(f => f.Code == "TIA1").FailedTests.ShouldBeNull();
        // The done report names the test left out and the project that defines it.
        L("parser").Report.ShouldNotBeNull().ShouldContain("Tianwen.Lib.Tests.ParserTests.ItParses (in Corpus)");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegStoredWithAMisplacedFailedTestTermIsRepairedOnFinishWithNoFailedTestsOnTheFlight()
    {
        // #1767, PDF333: the stored check already holds a term for a test the segment's project does not define.
        await Create();
        var plane = _state.Flights().Single(f => f.Code == "TIA1").Worktree;
        Directory.CreateDirectory(Path.Combine(plane, "Lib"));
        File.WriteAllText(Path.Combine(plane, "Lib", "X.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "Lib", "FooTests.cs"), "namespace X.Tests;\npublic class FooTests { [Fact] public void AFoo() { } }\n");
        Directory.CreateDirectory(Path.Combine(plane, "Corpus"));
        File.WriteAllText(Path.Combine(plane, "Corpus", "X.Corpus.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "Corpus", "ParserTests.cs"), "namespace X.Tests;\npublic class ParserTests { [Fact] public void ItParses() { } }\n");
        Git(plane, "add", ".");
        Commit(plane, "the plane holds the test projects");
        var planned = await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse", "done-when=It parses", "check=dotnet test Lib/X.Tests.csproj --filter FullyQualifiedName~Foo");
        planned.Ok.ShouldBeTrue(planned.Error);
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        _state.PutLeg(L("parser") with { Check = "dotnet test Lib/X.Tests.csproj --filter '((FullyQualifiedName~Foo)|Category=Invariant)|FullyQualifiedName~X.Tests.ParserTests.ItParses'" });

        var finished = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok");
        if (!finished.Ok) { throw new Xunit.Sdk.XunitException("finish refused: " + finished.Error); }

        const string repaired = "dotnet test Lib/X.Tests.csproj --filter '((FullyQualifiedName~Foo)|Category=Invariant)'";
        _checks.Runs.Single().Command.ShouldBe(repaired);
        L("parser").Check.ShouldBe(repaired);
        L("parser").Report.ShouldNotBeNull().ShouldContain("X.Tests.ParserTests.ItParses (in Corpus)");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ATestLeftOutByAFinishWhoseCheckFailedIsStillNamedWhenTheRetryFinishes()
    {
        // #1767 review round 2: the second rerun has nothing left to leave out, and must not wipe what the first one named.
        await Create();
        var plane = _state.Flights().Single(f => f.Code == "TIA1").Worktree;
        Directory.CreateDirectory(Path.Combine(plane, "Lib"));
        File.WriteAllText(Path.Combine(plane, "Lib", "X.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "Lib", "FooTests.cs"), "namespace X.Tests;\npublic class FooTests { [Fact] public void AFoo() { } }\n");
        Directory.CreateDirectory(Path.Combine(plane, "Corpus"));
        File.WriteAllText(Path.Combine(plane, "Corpus", "X.Corpus.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "Corpus", "ParserTests.cs"), "namespace X.Tests;\npublic class ParserTests { [Fact] public void ItParses() { } }\n");
        Git(plane, "add", ".");
        Commit(plane, "the plane holds the test projects");
        var planned = await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse", "done-when=It parses", "check=dotnet test Lib/X.Tests.csproj --filter FullyQualifiedName~Foo");
        planned.Ok.ShouldBeTrue(planned.Error);
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        _state.PutLeg(L("parser") with { Check = "dotnet test Lib/X.Tests.csproj --filter '((FullyQualifiedName~Foo)|Category=Invariant)|FullyQualifiedName~X.Tests.ParserTests.ItParses'" });
        _checks.Script.Enqueue(new CheckRun(1, "AFoo failed"));

        await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok");
        L("parser").State.ShouldBe(LegState.Flying);
        var finished = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok");
        if (!finished.Ok) { throw new Xunit.Sdk.XunitException("finish refused: " + finished.Error); }

        L("parser").Report.ShouldNotBeNull().ShouldContain("X.Tests.ParserTests.ItParses (in Corpus)");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheTestsTheRepairAndTheFailedTestsFoldLeaveOutAreAllNamedInTheDoneReport()
    {
        // #1767 review R1.1: the fold's left-out tests must not replace the repair's, and the leg keeps them (R1.3).
        await Create();
        var plane = _state.Flights().Single(f => f.Code == "TIA1").Worktree;
        Directory.CreateDirectory(Path.Combine(plane, "Lib"));
        File.WriteAllText(Path.Combine(plane, "Lib", "X.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "Lib", "FooTests.cs"), "namespace X.Tests;\npublic class FooTests { [Fact] public void AFoo() { } }\n");
        Directory.CreateDirectory(Path.Combine(plane, "Corpus"));
        File.WriteAllText(Path.Combine(plane, "Corpus", "X.Corpus.Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "Corpus", "ParserTests.cs"), "namespace X.Tests;\npublic class ParserTests { [Fact] public void ItParses() { } }\npublic class LexerTests { [Fact] public void ItLexes() { } }\n");
        Git(plane, "add", ".");
        Commit(plane, "the plane holds the test projects");
        var planned = await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse", "done-when=It parses", "check=dotnet test Lib/X.Tests.csproj --filter FullyQualifiedName~Foo");
        planned.Ok.ShouldBeTrue(planned.Error);
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        _state.PutLeg(L("parser") with { Check = "dotnet test Lib/X.Tests.csproj --filter '((FullyQualifiedName~Foo)|Category=Invariant)|FullyQualifiedName~X.Tests.ParserTests.ItParses'" });
        _state.UpdateFlight("TIA1", f => f with { FailedTests = ["X.Tests.LexerTests.ItLexes"] });

        var finished = await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok");
        if (!finished.Ok) { throw new Xunit.Sdk.XunitException("finish refused: " + finished.Error); }

        L("parser").Report.ShouldNotBeNull().ShouldContain("X.Tests.ParserTests.ItParses (in Corpus)");
        L("parser").Report.ShouldNotBeNull().ShouldContain("X.Tests.LexerTests.ItLexes (in Corpus)");
        L("parser").LeftOutTests.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegPlannedBeforeGetsTheInvariantTestsOnTheRerun()
    {
        await Create();
        (await Leg(Verbs.PlanLeg, "flight/TIA1", "name=parser", "goal=Parse", "done-when=It parses", "check=dotnet test Tianwen.slnx --filter FullyQualifiedName~Foo")).Ok.ShouldBeTrue();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        _state.PutLeg(L("parser") with { Check = "dotnet test Tianwen.slnx --filter FullyQualifiedName~Foo" });

        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "ok")).Ok.ShouldBeTrue();
        _checks.Runs.Single().Command.ShouldBe(Widened);
        L("parser").Check.ShouldBe(Widened);
    }
}
