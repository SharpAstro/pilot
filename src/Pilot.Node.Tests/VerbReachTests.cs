using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The verb reach of a leg's check (#1635 item 2): the Slow test classes that exercise the verbs and card kinds a change handles, over a fixture
/// folder with a Verbs class, product sources, a test project and a <c>git diff -U0</c> text. No process, milliseconds, the folder removed after.
/// </summary>
public sealed class VerbReachTests : IDisposable
{
    private readonly string _plane = Path.Combine(Path.GetTempPath(), "p2v-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() => TestDirs.DeleteTree(_plane);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_plane, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path).ShouldNotBeNull());
        File.WriteAllText(path, text);
    }

    private void Project(string name, string? reference = null)
    {
        var refs = reference is null ? "" : $"<ItemGroup><ProjectReference Include=\"..\\{reference}\\{reference}.csproj\" /></ItemGroup>";
        Write($"src/{name}/{name}.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\">{refs}</Project>");
    }

    private const string Slow = "[Trait(\"Category\", \"Slow\")]";

    private void TestClass(string name, string body, string trait = Slow, string declaration = "public class", string bases = "")
    {
        Write($"src/Node.Tests/{name}.cs", $"namespace Node.Tests;\n{trait}\n{declaration} {name}{bases}\n{{\n    [Fact] public void Runs() {{ {body} }}\n}}\n");
    }

    private const string VerbsSource = "namespace C;\npublic static class Verbs\n{\n    public const string FinishLeg = \"finish-leg\";\n    public const string PlanLeg = \"plan-leg\";\n    public const string Note = \"note\";\n}\n";

    // PIL1410's shape: a dispatcher whose 'case Verbs.FinishLeg:' section calls FinishAsync, which calls the refusal helper (line 22 is its last line).
    private const string Leg =
        "namespace N;\npublic class Leg\n{\n    public string Dispatch(string verb)\n    {\n        switch (verb)\n        {\n" +
        "            case Verbs.FinishLeg:\n                return FinishAsync();\n            case Verbs.PlanLeg:\n                return Plan();\n        }\n        return \"\";\n    }\n" +
        "    private string FinishAsync()\n    {\n        return Refusal();\n    }\n    private string Refusal()\n    {\n" +
        "        state.RaiseCard(CardBin.ForYou, CardKinds.ReviewNotesLeg, \"s\", \"t\");\n        return \"no\";\n    }\n    private string Plan() { return \"p\"; }\n}\n";

    private static string Diff(string file, int line) => $"diff --git a/{file} b/{file}\n--- a/{file}\n+++ b/{file}\n@@ -{line} +{line} @@\n";

    private const string LegDiff = "src/Node/Leg.cs";

    private void Fixture()
    {
        Project("Contracts");
        Write("src/Contracts/Verbs.cs", VerbsSource);
        Project("Node", "Contracts");
        Write("src/Node/Leg.cs", Leg);
        Project("Node.Tests", "Node");
        TestClass("PlainTests", "_ = 1;", trait: "");
    }

    private List<string> SlowOf(string file, int line) =>
        CheckReach.Of(_plane, Diff(file, line)).SingleOrDefault()?.SlowClasses ?? [];

    [Fact]
    public void AChangedLineNamingAVerbReachesTheSlowClassesThatNameIt()
    {
        Fixture();
        Write("src/Node/Other.cs", "namespace N;\npublic class Other\n{\n    public string V() { return Verbs.PlanLeg; }\n}\n");
        TestClass("PlanTests", "_ = Verbs.PlanLeg;");
        TestClass("FinishTests", "_ = Verbs.FinishLeg;");

        SlowOf("src/Node/Other.cs", 4).ShouldBe(["Node.Tests.PlanTests"]);
    }

    [Fact]
    public void ARefusalHelperThatFinishAsyncCallsReachesFinishLegThroughTheCaseSectionAndTheCardKind()
    {
        Fixture();
        TestClass("HoldingPrReadyTests", "_ = Verbs.FinishLeg;");
        TestClass("NotesCapPrReadyTests", "_ = Verbs.FinishLeg;");
        TestClass("PlanTests", "_ = Verbs.PlanLeg;");
        TestClass("KindTests", "_ = CardKinds.ReviewNotesLeg;");

        // Line 22 is in Refusal: FinishAsync calls it, Dispatch's 'case Verbs.FinishLeg:' section calls FinishAsync (depth 2). PlanLeg is not reached.
        SlowOf(LegDiff, 22).ShouldBe(["Node.Tests.HoldingPrReadyTests", "Node.Tests.KindTests", "Node.Tests.NotesCapPrReadyTests"]);
    }

    [Fact]
    public void AChangeInAMethodThatAVerbArmCallsReachesTheVerb()
    {
        Fixture();
        Write("src/Node/Arms.cs",
            "namespace N;\npublic class Arms\n{\n    public string Run(string verb) => verb switch\n    {\n        Verbs.Note => Prepare(),\n        _ => \"\",\n    };\n    private string Prepare() { return \"x\"; }\n}\n");
        TestClass("NoteTests", "_ = Verbs.Note;");

        SlowOf("src/Node/Arms.cs", 9).ShouldBe(["Node.Tests.NoteTests"]);
    }

    [Fact]
    public void AChangeInTheSectionItselfReachesItsVerbWithoutAnyCall()
    {
        Fixture();
        TestClass("PlanTests", "_ = Verbs.PlanLeg;");
        TestClass("FinishTests", "_ = Verbs.FinishLeg;");

        // Line 11 is 'return Plan();' inside 'case Verbs.PlanLeg:'.
        SlowOf(LegDiff, 11).ShouldBe(["Node.Tests.PlanTests"]);
    }

    [Fact]
    public void AHelperCalledFromMoreThanFiveMethodsStopsTheWalkAndReachesNoVerb()
    {
        Fixture();
        var callers = string.Concat(Enumerable.Range(1, 5).Select(i => $"    public string M{i}() {{ return Helper(); }}\n"));
        Write("src/Node/Shared.cs",
            "namespace N;\npublic class Shared\n{\n    public string D(string v)\n    {\n        switch (v)\n        {\n            case Verbs.Note:\n                return Helper();\n        }\n        return \"\";\n    }\n" +
            callers + "    public string Helper() { return \"h\"; }\n}\n");
        TestClass("NoteTests", "_ = Verbs.Note;");

        // Helper has six callers (the dispatcher and five more): a shared helper reaches every verb and says nothing. Line 19 is its body.
        CheckReach.Of(_plane, Diff("src/Node/Shared.cs", 18)).ShouldBeEmpty();
        // With five callers it still reaches the verb.
        Write("src/Node/Shared.cs",
            "namespace N;\npublic class Shared\n{\n    public string D(string v)\n    {\n        switch (v)\n        {\n            case Verbs.Note:\n                return Helper();\n        }\n        return \"\";\n    }\n" +
            string.Concat(Enumerable.Range(1, 4).Select(i => $"    public string M{i}() {{ return Helper(); }}\n")) + "    public string Helper() { return \"h\"; }\n}\n");
        SlowOf("src/Node/Shared.cs", 17).ShouldBe(["Node.Tests.NoteTests"]);
    }

    [Fact]
    public void TheWalkGoesNoFurtherThanThreeCallersUp()
    {
        Fixture();
        Write("src/Node/Chain.cs",
            "namespace N;\npublic class Chain\n{\n    public string D(string v)\n    {\n        switch (v)\n        {\n            case Verbs.Note:\n                return A();\n        }\n        return \"\";\n    }\n" +
            "    private string A() { return B(); }\n    private string B() { return C(); }\n    private string C() { return Leaf(); }\n    private string Leaf() { return \"x\"; }\n}\n");
        TestClass("NoteTests", "_ = Verbs.Note;");

        // Leaf <- C <- B <- A <- D: from Leaf the dispatcher is four callers up, from C it is three.
        CheckReach.Of(_plane, Diff("src/Node/Chain.cs", 16)).ShouldBeEmpty();
        SlowOf("src/Node/Chain.cs", 15).ShouldBe(["Node.Tests.NoteTests"]);
    }

    [Fact]
    public void ACardKindOfARaiseCardCallInAChangedMethodReachesTheClassesNamingIt()
    {
        Fixture();
        TestClass("KindTests", "_ = CardKinds.ReviewNotesLeg;");
        TestClass("OtherKindTests", "_ = CardKinds.Stale;");

        SlowOf(LegDiff, 21).ShouldBe(["Node.Tests.KindTests"]);
    }

    [Fact]
    public void OnlyNonAbstractClassesWithASlowTestOnTheMethodTheClassOrABaseAreTaken()
    {
        Fixture();
        TestClass("OnMethod", "_ = Verbs.PlanLeg;", trait: "");
        Write("src/Node.Tests/OnMethod.cs", "namespace Node.Tests;\npublic class OnMethod\n{\n    [Fact, Trait(\"Category\", \"Slow\")] public void Runs() { _ = Verbs.PlanLeg; }\n}\n");
        TestClass("OnClass", "_ = Verbs.PlanLeg;");
        TestClass("BaseOfAll", "_ = 1;", declaration: "public abstract class");
        TestClass("Inheriting", "_ = Verbs.PlanLeg;", trait: "", bases: " : BaseOfAll");
        Write("src/Node.Tests/Inheriting.cs", "namespace Node.Tests;\npublic class Inheriting : BaseOfAll\n{\n    [Fact] public void Own() { _ = Verbs.PlanLeg; }\n}\n");
        Write("src/Node.Tests/BaseOfAll.cs", "namespace Node.Tests;\n[Trait(\"Category\", \"Slow\")]\npublic abstract class BaseOfAll\n{\n    [Fact] public void Shared() { }\n}\n");
        TestClass("NotSlow", "_ = Verbs.PlanLeg;", trait: "");
        TestClass("AbstractNamer", "_ = Verbs.PlanLeg;", declaration: "public abstract class");
        Write("src/Node/Other.cs", "namespace N;\npublic class Other\n{\n    public string V() { return Verbs.PlanLeg; }\n}\n");

        SlowOf("src/Node/Other.cs", 4).ShouldBe(["Node.Tests.Inheriting", "Node.Tests.OnClass", "Node.Tests.OnMethod"]);
    }

    [Fact]
    public void ThePilot1410ShapePastTheCapTakesTheTwoClassesNamingTheCardKindFirstAndSaysTheRestLeftToCi()
    {
        Fixture();
        for (var i = 0; i < 15; i++)
        {
            var kind = i is 6 or 11 ? " _ = CardKinds.ReviewNotesLeg;" : "";
            TestClass("Finish" + i.ToString("00") + "Tests", "_ = Verbs.FinishLeg;" + kind);
        }

        var reached = CheckReach.Of(_plane, Diff(LegDiff, 22)).Single();

        reached.SlowClasses.ShouldNotBeNull().Count.ShouldBe(CheckReach.MaxSlowClassesPerProject);
        reached.SlowClasses.ShouldContain("Node.Tests.Finish06Tests");
        reached.SlowClasses.ShouldContain("Node.Tests.Finish11Tests");
        reached.SlowLeft.ShouldBe(15 - CheckReach.MaxSlowClassesPerProject);

        const string check = "cd src && dotnet build Pilot.slnx -c Release && dotnet test Node.Tests -c Release --no-build --filter FullyQualifiedName~PlainTests";
        var widened = CheckReach.Widen(check, _plane, Diff(LegDiff, 22));
        widened.LeftToCi.ShouldHaveSingleItem().ShouldContain("other 3");
        widened.Check.ShouldContain("FullyQualifiedName~Node.Tests.Finish06Tests.");
        widened.Check.ShouldNotContain("Finish14Tests");
    }

    [Fact]
    public void TheReachedSlowClassesAreOredIntoTheSegmentAsWholeClassesWithTheirSlowTests()
    {
        Fixture();
        Project("Other.Tests");
        Write("src/Other.Tests/OtherTests.cs", "namespace O.Tests;\npublic class OtherTests\n{\n    [Fact] public void Runs() { }\n}\n");
        TestClass("FinishTests", "_ = Verbs.FinishLeg;");
        const string check = "cd src && dotnet test Other.Tests -c Release --no-build --filter FullyQualifiedName~OtherTests";
        const string running = "cd src && dotnet test Node.Tests -c Release --filter FullyQualifiedName~PlainTests";

        CheckReach.Widen(check, _plane, Diff(LegDiff, 22)).Check
            .ShouldBe(check + " && dotnet test Node.Tests -c Release --filter 'Category=Invariant|Category=AddedByReach|(FullyQualifiedName~Node.Tests.FinishTests.)'");
        CheckReach.Widen(running, _plane, Diff(LegDiff, 22)).Check
            .ShouldBe("cd src && dotnet test Node.Tests -c Release --filter '(FullyQualifiedName~PlainTests)|(FullyQualifiedName~Node.Tests.FinishTests.)'");
    }

    [Fact]
    public void ARepoWithNoVerbsClassGetsNoVerbReachAndWideningTwiceChangesNothing()
    {
        Fixture();
        TestClass("FinishTests", "_ = Verbs.FinishLeg;");
        const string check = "cd src && dotnet test Node.Tests -c Release --filter FullyQualifiedName~PlainTests";

        var once = CheckReach.Widen(check, _plane, Diff(LegDiff, 22)).Check;
        once.ShouldNotBe(check);
        CheckReach.Widen(once, _plane, Diff(LegDiff, 22)).Check.ShouldBe(once);

        File.Delete(Path.Combine(_plane, "src", "Contracts", "Verbs.cs"));
        CheckReach.Of(_plane, Diff(LegDiff, 22)).ShouldBeEmpty();
    }
}
