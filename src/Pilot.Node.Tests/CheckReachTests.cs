using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A leg's check widened to the test projects its change reaches (#1635 item 1), over a fixture folder: a csproj graph, sources and a
/// <c>git diff -U0</c> text. No process, milliseconds, the folder removed after.
/// </summary>
public sealed class CheckReachTests : IDisposable
{
    private readonly string _plane = Path.Combine(Path.GetTempPath(), "p2r-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() => TestDirs.DeleteTree(_plane);

    private const string FlightPhases = "namespace C;\npublic static class FlightPhases\n{\n    public const string A = \"a\";\n    public static string QueuedText => \"q\";\n}\npublic static class Other { }\n";

    private const string Diff = "diff --git a/src/Contracts/FlightPhases.cs b/src/Contracts/FlightPhases.cs\n--- a/src/Contracts/FlightPhases.cs\n+++ b/src/Contracts/FlightPhases.cs\n@@ -5 +5 @@\n-    public static string QueuedText => \"p\";\n+    public static string QueuedText => \"q\";\n";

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

    private void TestClass(string project, string name, string body = "", string trait = "")
    {
        var ns = project;
        Write($"src/{project}/{name}.cs", $"namespace {ns};\n{trait}\npublic class {name}\n{{\n    [Fact] public void Runs() {{ {body} }}\n}}\n");
    }

    // The PIL1190 shape: Contracts <- Gui <- Gui.Tests, the tests reading FlightPhases reach it through Gui.
    private void Fixture()
    {
        Project("Contracts");
        Write("src/Contracts/FlightPhases.cs", FlightPhases);
        Project("Gui", "Contracts");
        Project("Gui.Tests", "Gui");
        TestClass("Gui.Tests", "FlightPhaseTests", "_ = C.FlightPhases.QueuedText;");
        TestClass("Gui.Tests", "FlightMapStateTests", "_ = C.FlightPhases.A;");
        TestClass("Gui.Tests", "PageTests", "_ = 1;");
        TestClass("Gui.Tests", "SlowReadingTests", "_ = C.FlightPhases.A;", "[Trait(\"Category\", \"Slow\")]");
        Project("Other.Tests");
        TestClass("Other.Tests", "OtherTests");
    }

    private const string Check = "cd src && dotnet build Pilot.slnx -c Release && dotnet test Other.Tests -c Release --no-build --filter FullyQualifiedName~OtherTests";

    private const string Appended = " && dotnet test Gui.Tests -c Release --filter '((FullyQualifiedName~Gui.Tests.FlightMapStateTests.|FullyQualifiedName~Gui.Tests.FlightPhaseTests.|FullyQualifiedName~Gui.Tests.SlowReadingTests.)&Category!=Slow)|Category=Invariant'";

    [Fact]
    public void AChangeToATypeInContractsAddsASegmentForTheGuiTestsThatReadItWithTheSlowOnesLeftOutAndTheInvariants()
    {
        Fixture();

        var widened = CheckReach.Widen(Check, _plane, Diff);

        // The classes that read FlightPhases, found in a file naming it; PageTests does not read it and is left out. A Slow class stays in the list
        // (its tests are left out by the Category!=Slow term, not by the class).
        widened.Check.ShouldBe(Check + Appended);
        widened.LeftToCi.ShouldBeEmpty();
    }

    [Fact]
    public void ADeletionOnlyHunkCountsAtItsPositionAndAChangeOutsideTheTypeReachesNothing()
    {
        Fixture();
        const string deletion = "+++ b/src/Contracts/FlightPhases.cs\n@@ -5 +4,0 @@\n-    gone\n";
        const string elsewhereInOther = "+++ b/src/Contracts/FlightPhases.cs\n@@ -7 +7 @@\n";

        Fixture();
        CheckReach.Of(_plane, deletion).Single().Classes.Count.ShouldBe(3);
        // Line 7 is the Other type: no test reads it.
        CheckReach.Of(_plane, elsewhereInOther).ShouldBeEmpty();
    }

    [Fact]
    public void AChangeInATestProjectOrADeletedFileReachesNothing()
    {
        Fixture();

        CheckReach.Widen(Check, _plane, "+++ b/src/Gui.Tests/PageTests.cs\n@@ -3 +3 @@\n").Check.ShouldBe(Check);
        CheckReach.Widen(Check, _plane, "+++ /dev/null\n@@ -1,7 +0,0 @@\n").Check.ShouldBe(Check);
        CheckReach.Widen(Check, _plane, "").Check.ShouldBe(Check);
    }

    [Fact]
    public void AReachedProjectWithNoReadingClassGetsItsInvariantsAloneAndNothingWhenItHasNone()
    {
        Project("Contracts");
        Write("src/Contracts/FlightPhases.cs", FlightPhases);
        Project("Guard.Tests", "Contracts");
        TestClass("Guard.Tests", "GuardTests", "_ = 1;", "[Trait(\"Category\", \"Invariant\")]");
        Project("Plain.Tests", "Contracts");
        TestClass("Plain.Tests", "PlainTests", "_ = 1;");
        Project("Other.Tests");
        TestClass("Other.Tests", "OtherTests");

        var widened = CheckReach.Widen(Check, _plane, Diff);

        widened.Check.ShouldBe(Check + " && dotnet test Guard.Tests -c Release --filter 'Category=Invariant'");
    }

    [Fact]
    public void PastThePerProjectCapOnlyTheInvariantsRunAndTheCountIsLeftToCiSaid()
    {
        Fixture();
        for (var i = 0; i < CheckReach.MaxClassesPerProject; i++)
        {
            TestClass("Gui.Tests", "Extra" + i + "Tests", "_ = C.FlightPhases.A;");
        }
        TestClass("Gui.Tests", "GuardTests", "_ = 1;", "[Trait(\"Category\", \"Invariant\")]");

        var widened = CheckReach.Widen(Check, _plane, Diff);

        widened.Check.ShouldBe(Check + " && dotnet test Gui.Tests -c Release --filter 'Category=Invariant'");
        widened.LeftToCi.ShouldHaveSingleItem().ShouldContain($"{CheckReach.MaxClassesPerProject + 3} test classes");
    }

    [Fact]
    public void AProjectTheCheckRunsWithAFilterGetsTheMissingClassesOredIn()
    {
        Fixture();
        const string check = "cd src && dotnet test Gui.Tests -c Release --filter FullyQualifiedName~FlightPhaseTests";

        var widened = CheckReach.Widen(check, _plane, Diff);

        widened.Check.ShouldBe("cd src && dotnet test Gui.Tests -c Release --filter '(FullyQualifiedName~FlightPhaseTests)|((FullyQualifiedName~Gui.Tests.FlightMapStateTests.|FullyQualifiedName~Gui.Tests.SlowReadingTests.)&Category!=Slow)'");
    }

    [Fact]
    public void AProjectRunWithNoFilterAnMtpSegmentAndACheckWithNoFilteredVsTestAreLeftAlone()
    {
        Fixture();
        // A filtered segment elsewhere makes the check one that is widened; Gui.Tests runs whole in it.
        var unfiltered = Check + " && dotnet test Gui.Tests -c Release --no-build";
        var platform = Check + " && dotnet test --project Gui.Tests -c Release --filter-class Gui.Tests.PageTests";
        const string noFilter = "cd src && dotnet test Other.Tests -c Release";

        CheckReach.Widen(unfiltered, _plane, Diff).Check.ShouldBe(unfiltered);
        CheckReach.Widen(platform, _plane, Diff).Check.ShouldBe(platform);
        CheckReach.Widen(noFilter, _plane, Diff).Check.ShouldBe(noFilter);
    }

    [Fact]
    public void WideningTwiceChangesNothing()
    {
        Fixture();
        const string running = "cd src && dotnet test Gui.Tests -c Release --filter FullyQualifiedName~FlightPhaseTests";

        foreach (var check in new[] { Check, running })
        {
            var once = CheckReach.Widen(check, _plane, Diff).Check;
            once.ShouldNotBe(check);
            CheckReach.Widen(once, _plane, Diff).Check.ShouldBe(once);
        }
    }

    [Fact]
    public void ACheckWithoutCdNamesTheProjectFromThePlanesRoot()
    {
        Fixture();
        const string check = "dotnet test src/Other.Tests -c Release --filter FullyQualifiedName~OtherTests";

        CheckReach.Widen(check, _plane, Diff).Check.ShouldStartWith(check + " && dotnet test src/Gui.Tests -c Release --filter ");
    }
}
