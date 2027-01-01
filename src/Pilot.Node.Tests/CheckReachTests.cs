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

    private const string Appended = " && dotnet test Gui.Tests -c Release --filter 'Category=Invariant|Category=AddedByReach|((FullyQualifiedName~Gui.Tests.FlightMapStateTests.|FullyQualifiedName~Gui.Tests.FlightPhaseTests.|FullyQualifiedName~Gui.Tests.SlowReadingTests.)&Category!=Slow)'";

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

    // PIL1190's shape: one file changes a record read by many classes and the static class the change is for, read by two.
    private const string FlightRow = "namespace C;\npublic sealed record FlightRow(string Code)\n{\n    public string? QueuedSince { get; init; }\n}\npublic static class FlightPhases\n{\n    public static string QueuedText(FlightRow f) => f.QueuedSince ?? \"\";\n}\n";

    private const string RowDiff = "+++ b/src/Contracts/FlightRow.cs\n@@ -4 +4 @@\n@@ -8 +8 @@\n";

    private const int RowReaders = CheckReach.MaxClassesPerProject + 3;

    private void RowFixture()
    {
        Project("Contracts");
        Write("src/Contracts/FlightRow.cs", FlightRow);
        Project("Gui.Tests", "Contracts");
        for (var i = 0; i < RowReaders; i++)
        {
            TestClass("Gui.Tests", "Row" + i.ToString("00") + "Tests", "_ = new C.FlightRow(\"x\");");
        }
        TestClass("Gui.Tests", "FlightPhaseTests", "_ = C.FlightPhases.QueuedText(new C.FlightRow(\"x\"));");
        TestClass("Gui.Tests", "FlightMapStateTests", "_ = C.FlightPhases.QueuedText(new C.FlightRow(\"y\"));");
        TestClass("Gui.Tests", "GuardTests", "_ = 1;", "[Trait(\"Category\", \"Invariant\")]");
        Project("Other.Tests");
        TestClass("Other.Tests", "OtherTests");
    }

    [Fact]
    public void PastThePerProjectCapTheClassesReadingTheRarestChangedTypeAreTakenAndTheRestSaidAsLeftToCi()
    {
        RowFixture();

        var reached = CheckReach.Of(_plane, RowDiff).Single();
        var widened = CheckReach.Widen(Check, _plane, RowDiff);

        // FlightPhases is read by two classes and FlightRow by thirty: the two come first, the cap is filled from the rest.
        reached.Classes.Count.ShouldBe(CheckReach.MaxClassesPerProject);
        reached.Classes.ShouldContain("Gui.Tests.FlightPhaseTests");
        reached.Classes.ShouldContain("Gui.Tests.FlightMapStateTests");
        reached.ClassesLeft.ShouldBe(RowReaders + 2 - CheckReach.MaxClassesPerProject);
        widened.Check.ShouldContain("FullyQualifiedName~Gui.Tests.FlightPhaseTests.");
        widened.Check.ShouldContain("FullyQualifiedName~Gui.Tests.FlightMapStateTests.");
        widened.Check.ShouldEndWith("&Category!=Slow)'");
        widened.LeftToCi.ShouldHaveSingleItem().ShouldBe(
            $"Gui.Tests: {RowReaders + 2} test classes read a changed type, over the cap of {CheckReach.MaxClassesPerProject}, so the check runs the {CheckReach.MaxClassesPerProject} reading its rarest changed types and CI runs the other {RowReaders + 2 - CheckReach.MaxClassesPerProject}");
    }

    [Fact]
    public void AProjectTheCheckRunsWholeLeavesNothingToCiPastTheCap()
    {
        RowFixture();
        var whole = Check + " && dotnet test Gui.Tests -c Release --no-build";

        var widened = CheckReach.Widen(whole, _plane, RowDiff);

        widened.Check.ShouldBe(whole);
        widened.LeftToCi.ShouldBeEmpty();
    }

    [Fact]
    public void AnAppendedSegmentSkipsTheBuildWhenTheChecksSolutionHoldsTheProject()
    {
        Fixture();
        Write("src/Pilot.slnx", "<Solution>\n  <Project Path=\"Gui.Tests/Gui.Tests.csproj\" />\n</Solution>\n");

        CheckReach.Widen(Check, _plane, Diff).Check.ShouldBe(Check + Appended.Replace("-c Release --filter", "-c Release --no-build --filter"));
    }

    [Fact]
    public void ANestedReadingClassIsNamedAsVsTestNamesIt()
    {
        Fixture();
        Write("src/Gui.Tests/Outer.cs", "namespace Gui.Tests;\npublic class Outer\n{\n    public class InnerTests\n    {\n        [Fact] public void Runs() { _ = C.FlightPhases.A; }\n    }\n}\n");

        CheckReach.Of(_plane, Diff).Single(r => r.Folder.EndsWith("Gui.Tests", StringComparison.Ordinal)).Classes.ShouldContain("Gui.Tests.Outer+InnerTests");
    }

    [Fact]
    public void AStoredReachTermWhoseClassIsGoneIsDroppedAtTheNextWidening()
    {
        Fixture();
        var stored = CheckReach.Widen(Check, _plane, Diff).Check;
        File.Delete(Path.Combine(_plane, "src", "Gui.Tests", "FlightMapStateTests.cs"));

        CheckReach.Widen(stored, _plane, Diff).Check.ShouldBe(Check + Appended.Replace("FullyQualifiedName~Gui.Tests.FlightMapStateTests.|", ""));
        // A group left empty goes with its '|'; the worker's own terms stay.
        const string running = "cd src && dotnet test Gui.Tests -c Release --filter '(FullyQualifiedName~FlightPhaseTests)|((FullyQualifiedName~Gui.Tests.GoneTests.)&Category!=Slow)|(FullyQualifiedName~Gui.Tests.AlsoGone.)'";
        CheckReach.Prune(running, _plane).ShouldBe("cd src && dotnet test Gui.Tests -c Release --filter '(FullyQualifiedName~FlightPhaseTests)'");
    }

    [Theory]
    [InlineData("(FullyQualifiedName~N.A.)|Category=Invariant", "FullyQualifiedName~N.A.")]
    [InlineData("((FullyQualifiedName~N.A.)|Category=Invariant)|((FullyQualifiedName~N.B.)&Category!=Slow)|(FullyQualifiedName~N.C.)", "FullyQualifiedName~N.A.")]
    [InlineData("((FullyQualifiedName~A|Name~x\\(1\\))|Category=Invariant)|FullyQualifiedName~N.B.Runs", "FullyQualifiedName~A|Name~x\\(1\\)")]
    [InlineData("((FullyQualifiedName~N.A.)|FullyQualifiedName~B)|Category=Invariant", "(FullyQualifiedName~N.A.)|FullyQualifiedName~B")]
    [InlineData("FullyQualifiedName~A", "FullyQualifiedName~A")]
    [InlineData("Category=Invariant|FullyQualifiedName~A", "Category=Invariant|FullyQualifiedName~A")]
    [InlineData("Category=Invariant|(FullyQualifiedName~N.C.)", "Category=Invariant|(FullyQualifiedName~N.C.)")]
    [InlineData("(Category=Invariant|(FullyQualifiedName~N.C.))|((FullyQualifiedName~N.B.)&Category!=Slow)", "Category=Invariant|(FullyQualifiedName~N.C.)")]
    [InlineData("(Category=Invariant)|FullyQualifiedName~A", "(Category=Invariant)|FullyQualifiedName~A")]
    [InlineData("Category=Invariant|Category=AddedByReach|(FullyQualifiedName~N.C.)", "")]
    [InlineData("(Category=Invariant|Category=AddedByReach)|(FullyQualifiedName~N.C.)", "")]
    [InlineData("((Category=Invariant|Category=AddedByReach|(FullyQualifiedName~N.C.))|((FullyQualifiedName~N.B.)&Category!=Slow))|FullyQualifiedName~N.D.Runs", "")]
    [InlineData("((FullyQualifiedName~N.B.)&Category!=Slow)|(FullyQualifiedName~N.C.)|Category=Invariant", "")]
    public void ThePlannedPartOfAWidenedFilterIsReadApartFromWhatTheNodeAdded(string expression, string planned)
    {
        var (start, length) = CheckReach.Planned(expression);

        expression.Substring(start, length).ShouldBe(planned);
    }

    [Fact]
    public void AGoneTermTheCheckWasPlannedWithIsNotPrunedWithTheReachTerms()
    {
        Fixture();
        const string stored = "cd src && dotnet test Gui.Tests -c Release --filter '((FullyQualifiedName~Gui.Tests.GoneTests.)|Category=Invariant)";

        CheckReach.Prune(stored + "|(FullyQualifiedName~Gui.Tests.AlsoGone.)'", _plane).ShouldBe(stored + "'");

        // Planned with the invariants first, in either quotes: as the worker wrote it. The node's own segment says it is.
        const string first = "cd src && dotnet test Gui.Tests -c Release --filter ";
        foreach (var planned in new[] { first + "'Category=Invariant|(FullyQualifiedName~Gui.Tests.GoneTests.)'", first + "\"Category=Invariant|(FullyQualifiedName~Gui.Tests.GoneTests.)\"" })
        {
            CheckReach.Prune(planned, _plane).ShouldBe(planned);
        }
        CheckReach.Prune(first + "'Category=Invariant|Category=AddedByReach|(FullyQualifiedName~Gui.Tests.GoneTests.)'", _plane)
            .ShouldBe(first + "'Category=Invariant|Category=AddedByReach'");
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
