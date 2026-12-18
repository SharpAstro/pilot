using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A leg's finish reruns its check widened to the test projects its change reaches, and stores what it ran (#1635 item 1).</summary>
public sealed class CheckReachFinishTests : LegCommanderTestsBase
{
    private static void Write(string plane, string relative, string text)
    {
        var path = Path.Combine(plane, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? plane);
        File.WriteAllText(path, text);
    }

    // Slow: the flight's diff is read from a real git plane, which the in-memory model of these tests does not hold files for.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFinishRunsAndStoresTheCheckWidenedToTheTestClassesTheChangeReaches()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        var plane = _state.Flights().Single(f => f.Code == "TIA1").Worktree;
        Write(plane, "src/Contracts/Contracts.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write(plane, "src/Contracts/FlightPhases.cs", "namespace C;\npublic static class FlightPhases\n{\n    public const string QueuedText = \"queued\";\n}\n");
        Write(plane, "src/Gui.Tests/Gui.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\Contracts\\Contracts.csproj\" /></ItemGroup></Project>");
        Write(plane, "src/Gui.Tests/FlightPhaseTests.cs", "namespace G.Tests;\npublic class FlightPhaseTests\n{\n    [Fact] public void Runs() { var t = FlightPhases.QueuedText; }\n}\n");
        Write(plane, "src/Gui.Tests/PageTests.cs", "namespace G.Tests;\npublic class PageTests\n{\n    [Fact] public void Runs() { }\n}\n");
        Write(plane, "src/Other.Tests/Other.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write(plane, "src/Other.Tests/FooTests.cs", "namespace O.Tests;\npublic class FooTests\n{\n    [Fact] public void Runs() { }\n}\n");
        Git(plane, "add", ".");
        Commit(plane, "the plane holds the projects and the change");

        const string check = "dotnet test src/Other.Tests/Other.Tests.csproj --filter FullyQualifiedName~Foo";
        var planned = await Leg(Verbs.PlanLeg, "flight/TIA1", "name=phases", "goal=Queue", "done-when=It queues", "check=" + check);
        planned.Ok.ShouldBeTrue(planned.Error);
        await Leg(Verbs.StartLeg, "flight/TIA1/phases");

        var finished = await Leg(Verbs.FinishLeg, "flight/TIA1/phases", "done", "ok");
        finished.Ok.ShouldBeTrue(finished.Error);

        var ran = _checks.Runs.Single().Command;
        ran.ShouldContain("dotnet test src/Gui.Tests --filter '((FullyQualifiedName~G.Tests.FlightPhaseTests.)&Category!=Slow)");
        ran.ShouldNotContain("PageTests");
        L("phases").Check.ShouldBe(ran);
    }

    // Slow: as above, a real git plane.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFinishRunsTheSlowClassOfTheVerbTheChangeHandlesWithItsSlowTests()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["2", "Verbs"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        var plane = _state.Flights().Single(f => f.Code == "TIA2").Worktree;
        Write(plane, "src/Contracts/Contracts.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write(plane, "src/Contracts/Verbs.cs", "namespace C;\npublic static class Verbs\n{\n    public const string FinishLeg = \"finish-leg\";\n}\n");
        Write(plane, "src/Node/Node.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\Contracts\\Contracts.csproj\" /></ItemGroup></Project>");
        Write(plane, "src/Node/Leg.cs", "namespace N;\npublic class Leg\n{\n    public string Dispatch(string verb)\n    {\n        switch (verb)\n        {\n            case Verbs.FinishLeg:\n                return Refusal();\n        }\n        return \"\";\n    }\n    private string Refusal()\n    {\n        return \"no\";\n    }\n}\n");
        Write(plane, "src/Node.Tests/Node.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\Node\\Node.csproj\" /></ItemGroup></Project>");
        Write(plane, "src/Node.Tests/HoldingTests.cs", "namespace N.Tests;\n[Trait(\"Category\", \"Slow\")]\npublic class HoldingTests\n{\n    [Fact] public void Runs() { var v = Verbs.FinishLeg; }\n}\n");
        Write(plane, "src/Other.Tests/Other.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write(plane, "src/Other.Tests/FooTests.cs", "namespace O.Tests;\npublic class FooTests\n{\n    [Fact] public void Runs() { }\n}\n");
        Git(plane, "add", ".");
        Commit(plane, "the plane holds a verb and the Slow class that calls it");

        const string check = "dotnet test src/Other.Tests/Other.Tests.csproj --filter FullyQualifiedName~Foo";
        (await Leg(Verbs.PlanLeg, "flight/TIA2", "name=refuse", "goal=Refuse", "done-when=It refuses", "check=" + check)).Ok.ShouldBeTrue();
        await Leg(Verbs.StartLeg, "flight/TIA2/refuse");

        var finished = await Leg(Verbs.FinishLeg, "flight/TIA2/refuse", "done", "ok");
        finished.Ok.ShouldBeTrue(finished.Error);

        var ran = _checks.Runs.Single().Command;
        ran.Contains("dotnet test src/Node.Tests --filter '(FullyQualifiedName~N.Tests.HoldingTests.)", StringComparison.OrdinalIgnoreCase).ShouldBeTrue(ran);
        _state.Legs("TIA2").Single(l => l.Name == "refuse").Check.ShouldBe(ran);
    }
}
