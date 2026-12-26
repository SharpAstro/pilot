using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1168: PIL1160's fix round for failed checks changed comments and left the one failing test, which no brief named, and its next run
/// failed on it again. The send-back the round is briefed from names the tests the failed run's log names, with the word to run each before finishing.
/// </summary>
public sealed class ChecksFailedBriefTests : ReviewTestsBase
{
    private const string Test = "Pilot.Node.Tests.DesignCliTests.ATitleFromTheBriefIsCutToEightyCharacters";

    private const string Log = $"""
          Failed {Test} [12 ms]
          Error Message:
           Shouldly.ShouldAssertException : title.Length should be 80 but was 120
          Stack Trace:
             at {Test}() in /_/src/Pilot.Node.Tests/DesignCliTests.cs:line 40
        """;

    private async Task<FlightRow> PassedPr(string issue)
    {
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.")).Error.ShouldBeNull();
        PrHeadAsPushed(flight);
        return flight;
    }

    [Fact]
    public async Task AFixRoundForFailedChecksNamesTheTestsTheFailedRunNames()
    {
        var flight = await PassedPr("1168");
        var pr = _github.Pr.ShouldNotBeNull();
        _github.FailedRuns[(pr.Number, false)] = new FailedRun(44, "https://github.com/x/pilot/actions/runs/44", ["build (ubuntu-latest, linux-x64)"], Log);

        (await _legs.ChecksFailedAsync(flight.Code, pr.Head, Ct)).ShouldBeNull();

        // The send-back keeps it as the review's report, which the fix round's brief carries whole (Briefs.Fixer).
        var brief = _state.Flights().Single(f => f.Code == flight.Code).Review.ShouldNotBeNull().Report.ShouldNotBeNull();
        brief.ShouldContain($"The failed run names these tests: {Test}");
        brief.ShouldContain("Run each of them in your check before you finish");
        // Kept for the fix round's finish, whose rerun runs them (#1168).
        _state.Flights().Single(f => f.Code == flight.Code).FailedTests.ShouldBe([Test]);
    }

    [Fact]
    public void TheFailedTestsRideAlongInTheSegmentOfTheirProjectOnly()
    {
        const string check = "cd src && dotnet build Pilot.slnx -c Release && dotnet test Pilot.Node.Tests -c Release --no-build --filter FullyQualifiedName~Foo && dotnet test Pilot.Gui.Tests --no-build --filter FullyQualifiedName~Bar";

        var widened = InvariantChecks.WithTests(check, [Test, "Pilot.Gui.Tests.PageTests.ARow(page: \"home\")"]);

        widened.ShouldBe($"cd src && dotnet build Pilot.slnx -c Release && dotnet test Pilot.Node.Tests -c Release --no-build --filter '(FullyQualifiedName~Foo)|FullyQualifiedName~{Test}' && dotnet test Pilot.Gui.Tests --no-build --filter '(FullyQualifiedName~Bar)|FullyQualifiedName~Pilot.Gui.Tests.PageTests.ARow'");
        // A project file names its project too; a segment of another project, one with no filter, and a Testing Platform one are left alone.
        InvariantChecks.WithTests("dotnet test src/Pilot.Node.Tests/Pilot.Node.Tests.csproj --filter X", [Test]).ShouldBe($"dotnet test src/Pilot.Node.Tests/Pilot.Node.Tests.csproj --filter '(X)|FullyQualifiedName~{Test}'");
        InvariantChecks.WithTests("dotnet test Other.Tests --filter X", [Test]).ShouldBe("dotnet test Other.Tests --filter X");
        InvariantChecks.WithTests("dotnet test Pilot.Node.Tests", [Test]).ShouldBe("dotnet test Pilot.Node.Tests");
        // A solution runs every project in it.
        InvariantChecks.WithTests("dotnet test Pilot.slnx --filter X", [Test]).ShouldBe($"dotnet test Pilot.slnx --filter '(X)|FullyQualifiedName~{Test}'");
        InvariantChecks.WithTests("dotnet test --project Pilot.Node.Tests --filter-class Foo", [Test]).ShouldBe("dotnet test --project Pilot.Node.Tests --filter-class Foo");
        // Pilot.Node is a prefix of the test's name but names another project than Pilot.Node.Tests.
        InvariantChecks.WithTests("dotnet test Pilot.Node.IntegrationTests --filter X", [Test]).ShouldBe("dotnet test Pilot.Node.IntegrationTests --filter X");
        // The invariant guards' widening still reads the same.
        InvariantChecks.With("dotnet test X --filter FullyQualifiedName~Foo").ShouldBe("dotnet test X --filter '(FullyQualifiedName~Foo)|Category=Invariant'");
    }

    [Fact]
    public async Task AFailedRunThatCannotBeReadLeavesTheBriefSayingWhereToReadThem()
    {
        var flight = await PassedPr("1169");
        var pr = _github.Pr.ShouldNotBeNull();

        (await _legs.ChecksFailedAsync(flight.Code, pr.Head, Ct)).ShouldBeNull();

        // The send-back keeps it as the review's report, which the fix round's brief carries whole (Briefs.Fixer).
        var brief = _state.Flights().Single(f => f.Code == flight.Code).Review.ShouldNotBeNull().Report.ShouldNotBeNull();
        brief.ShouldContain("read them (gh pr checks");
        brief.ShouldNotContain("The failed run names these tests");
    }

    [Fact]
    public void ABriefNamesAtMostEightTestsAndCountsTheRest()
    {
        var why = LegCommander.ChecksFailedWhy(new string('a', 40), 7, [.. Enumerable.Range(1, 11).Select(i => $"Ns.FooTests.T{i}")]);

        why.ShouldContain("Ns.FooTests.T8 and 3 more");
        why.ShouldNotContain("Ns.FooTests.T9");
    }
}
