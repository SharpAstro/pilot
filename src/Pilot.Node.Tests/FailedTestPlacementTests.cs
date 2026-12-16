using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A CI-failed test is put on a check's filter only when a project that segment runs defines it, not when its namespace names the project (pilot #1767).</summary>
public sealed class FailedTestPlacementTests : IDisposable
{
    private const string Misplaced = "X.Tests.SpliceTests.ADraw";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ftp-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() => TestDirs.DeleteTree(_root);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path).ShouldNotBeNull());
        File.WriteAllText(path, text);
    }

    // X.Tests holds UnitTests; X.Corpus.Tests holds SpliceTests, in the namespace X.Tests (the issue's shape).
    private void IssuePlane()
    {
        Write("src/X.Tests/X.Tests.csproj", "<Project />");
        Write("src/X.Tests/UnitTests.cs", "namespace X.Tests;\npublic class UnitTests { [Fact] public void AUnit() { } }\n");
        Write("src/X.Corpus.Tests/X.Corpus.Tests.csproj", "<Project />");
        Write("src/X.Corpus.Tests/SpliceTests.cs", "namespace X.Tests;\npublic class SpliceTests { [Fact] public void ADraw() { } }\n");
    }

    [Fact]
    public void ATestAnotherProjectDefinesIsNotAddedAndIsReturnedAsLeftOut()
    {
        IssuePlane();
        const string check = "cd src && dotnet test X.Tests/X.Tests.csproj --filter FullyQualifiedName~UnitTests";

        var (placed, leftOut) = InvariantChecks.WithTests(check, [Misplaced], _root);

        placed.ShouldBe(check);
        leftOut.ShouldBe([Misplaced]);
        InvariantChecks.DefiningProject(_root, Misplaced).ShouldBe("X.Corpus.Tests");
    }

    [Fact]
    public void ACheckRunningBothProjectsGetsTheTermOnTheDefiningSegmentOnly()
    {
        IssuePlane();
        const string check = "cd src && dotnet test X.Tests/X.Tests.csproj --filter FullyQualifiedName~UnitTests && dotnet test X.Corpus.Tests/X.Corpus.Tests.csproj --filter FullyQualifiedName~Other";

        var (placed, leftOut) = InvariantChecks.WithTests(check, [Misplaced], _root);

        placed.ShouldBe($"cd src && dotnet test X.Tests/X.Tests.csproj --filter FullyQualifiedName~UnitTests && dotnet test X.Corpus.Tests/X.Corpus.Tests.csproj --filter '(FullyQualifiedName~Other)|FullyQualifiedName~{Misplaced}'");
        leftOut.ShouldBeEmpty();
    }

    [Fact]
    public void ATestTheProjectDefinesIsAddedThere()
    {
        IssuePlane();
        const string test = "X.Tests.UnitTests.AUnit";

        var (placed, leftOut) = InvariantChecks.WithTests("cd src && dotnet test X.Tests/X.Tests.csproj --filter FullyQualifiedName~Other", [test], _root);

        placed.ShouldBe($"cd src && dotnet test X.Tests/X.Tests.csproj --filter '(FullyQualifiedName~Other)|FullyQualifiedName~{test}'");
        leftOut.ShouldBeEmpty();
    }

    [Fact]
    public void ATestASegmentTakesButWidenCannotAddIsLeftOutNotLost()
    {
        // R1.6: a filter whose expression holds a single quote (no quoting both shells agree on) is left as it is, so the test it would take is not run and must be named.
        IssuePlane();
        const string test = "X.Tests.UnitTests.AUnit";
        const string check = "cd src && dotnet test X.Tests/X.Tests.csproj --filter \"FullyQualifiedName~Other'Z\"";

        var (placed, leftOut) = InvariantChecks.WithTests(check, [test], _root);

        placed.ShouldBe(check);
        leftOut.ShouldBe([test]);
    }

    [Fact]
    public void ASolutionSegmentTakesATestOnlyWhenOneOfItsProjectsDefinesIt()
    {
        IssuePlane();
        Write("src/Pilot.slnx", "<Solution><Project Path=\"X.Tests/X.Tests.csproj\" /></Solution>");
        const string check = "cd src && dotnet test Pilot.slnx --filter FullyQualifiedName~Other";

        var (placed, leftOut) = InvariantChecks.WithTests(check, [Misplaced, "X.Tests.UnitTests.AUnit"], _root);

        placed.ShouldBe("cd src && dotnet test Pilot.slnx --filter '(FullyQualifiedName~Other)|FullyQualifiedName~X.Tests.UnitTests.AUnit'");
        leftOut.ShouldBe([Misplaced]);
    }

    private void Unchanged(string check)
    {
        var (repaired, leftOut) = InvariantChecks.Repaired(check, _root);
        repaired.ShouldBe(check);
        leftOut.ShouldBeEmpty();
    }

    private const string Both = "cd src && dotnet test X.Tests/X.Tests.csproj --filter '((FullyQualifiedName~UnitTests)|Category=Invariant)|FullyQualifiedName~" + Misplaced + "'";

    [Fact]
    public void ARepairDropsAMisplacedTermAndMovesItToTheSegmentThatRunsItsProject()
    {
        IssuePlane();
        const string check = Both + " && dotnet test X.Corpus.Tests/X.Corpus.Tests.csproj --filter FullyQualifiedName~Other";

        var (repaired, leftOut) = InvariantChecks.Repaired(check, _root);

        repaired.ShouldBe($"cd src && dotnet test X.Tests/X.Tests.csproj --filter '((FullyQualifiedName~UnitTests)|Category=Invariant)' && dotnet test X.Corpus.Tests/X.Corpus.Tests.csproj --filter '(FullyQualifiedName~Other)|FullyQualifiedName~{Misplaced}'");
        leftOut.ShouldBeEmpty();
    }

    [Fact]
    public void ARepairDropsAMisplacedTermAndReturnsItAsLeftOutWhenNoSegmentRunsItsProject()
    {
        IssuePlane();

        var (repaired, leftOut) = InvariantChecks.Repaired(Both, _root);

        repaired.ShouldBe("cd src && dotnet test X.Tests/X.Tests.csproj --filter '((FullyQualifiedName~UnitTests)|Category=Invariant)'");
        leftOut.ShouldBe([Misplaced]);
    }

    [Fact]
    public void ARepairKeepsATermTheSegmentsProjectDefines()
    {
        IssuePlane();
        var check = $"cd src && dotnet test X.Tests/X.Tests.csproj --filter '(FullyQualifiedName~Other)|FullyQualifiedName~X.Tests.UnitTests.AUnit'";

        Unchanged(check);
    }

    [Fact]
    public void ARepairNeverTouchesATermInsideTheGroup()
    {
        IssuePlane();
        var check = $"cd src && dotnet test X.Tests/X.Tests.csproj --filter '(FullyQualifiedName~{Misplaced})|Category=Invariant'";

        Unchanged(check);
    }

    [Fact]
    public void ARepairLeavesASegmentWhoseProjectCannotBeRead()
    {
        IssuePlane();
        var check = $"cd src && dotnet test Missing.Tests/Missing.Tests.csproj --filter '(FullyQualifiedName~Other)|FullyQualifiedName~{Misplaced}'";

        Unchanged(check);
    }

    [Fact]
    public void ARepairDropsATestTheFixRenamed()
    {
        IssuePlane();
        const string gone = "X.Tests.UnitTests.WasRenamed";
        var check = $"cd src && dotnet test X.Tests/X.Tests.csproj --filter '(FullyQualifiedName~Other)|FullyQualifiedName~{gone}'";

        var (repaired, leftOut) = InvariantChecks.Repaired(check, _root);

        repaired.ShouldBe("cd src && dotnet test X.Tests/X.Tests.csproj --filter '(FullyQualifiedName~Other)'");
        leftOut.ShouldBe([gone]);
    }

    [Fact]
    public void APlaneWithNoReadableProjectKeepsTheNamespaceRule()
    {
        Write("README.md", "nothing here");
        const string check = "dotnet test X.Tests --filter FullyQualifiedName~Other";

        var (placed, leftOut) = InvariantChecks.WithTests(check, [Misplaced], _root);

        placed.ShouldBe($"dotnet test X.Tests --filter '(FullyQualifiedName~Other)|FullyQualifiedName~{Misplaced}'");
        leftOut.ShouldBeEmpty();
    }
}
