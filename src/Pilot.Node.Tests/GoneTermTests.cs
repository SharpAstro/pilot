using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A check term whose tests are gone taken out of a segment's filter or replaced, with nothing else of it changed (#2288).</summary>
public sealed class GoneTermTests
{
    private const string Head = "dotnet test Tests -c Release --no-build ";

    private static Dictionary<string, List<string>> Gone(params (string Term, string[] Classes)[] terms) =>
        terms.ToDictionary(t => t.Term, t => t.Classes.ToList());

    private static string Without(string segment, Dictionary<string, List<string>> gone, bool invariant = true) =>
        FilterTerms.Without(segment, gone, invariant).Segment;

    [Fact]
    public void ADroppedTermOfAnOrLeavesTheRest() =>
        Without(Head + "--filter '(FullyQualifiedName~Gone|FullyQualifiedName~Kept)|Category=Invariant'", Gone(("FullyQualifiedName~Gone", [])))
            .ShouldBe(Head + "--filter '(FullyQualifiedName~Kept)|Category=Invariant'");

    [Fact]
    public void ADroppedTermOfAnAndGroupTakesTheGroupWithIt() =>
        Without(Head + "--filter 'Gone&Category!=Slow|FullyQualifiedName~Kept'", Gone(("FullyQualifiedName~Gone", [])))
            .ShouldBe(Head + "--filter 'FullyQualifiedName~Kept'");

    [Fact]
    public void NestedParenthesesStayBalanced() =>
        Without(Head + "--filter '((Name~Gone|FullyQualifiedName~Kept)&Category!=Slow|FullyQualifiedName~Also)|Category=Invariant'", Gone(("Name~Gone", [])))
            .ShouldBe(Head + "--filter '((FullyQualifiedName~Kept)&Category!=Slow|FullyQualifiedName~Also)|Category=Invariant'");

    [Fact]
    public void AReplacementByTwoClassesStaysInItsGroup() =>
        Without(Head + "--filter 'FullyQualifiedName~Gone&Category!=Slow'", Gone(("FullyQualifiedName~Gone", ["N.One", "N.Two"])))
            .ShouldBe(Head + "--filter '(FullyQualifiedName~N.One.|FullyQualifiedName~N.Two.)&Category!=Slow'");

    [Fact]
    public void TheOnlyTermLeavesTheInvariantTestsOrABuildOfTheProject()
    {
        var gone = Gone(("FullyQualifiedName~Gone", []));
        var segment = Head + "--filter '(FullyQualifiedName~Gone)|Category=Invariant'";

        var tests = FilterTerms.Without(segment, gone, invariant: true);
        tests.Segment.ShouldBe(Head + "--filter Category=Invariant");
        tests.NoneLeft.ShouldBeTrue();

        Without(segment, gone, invariant: false).ShouldBe("dotnet build Tests -c Release");
    }

    [Fact]
    public void APlatformClassValueGoesOnlyWhenAnotherStays()
    {
        var gone = Gone(("--filter-class N.Gone", []));

        Without(Head + "--filter-class N.Gone N.Kept", gone).ShouldBe(Head + "--filter-class N.Kept");
        Without(Head + "--filter-class N.Kept --filter-class N.Gone", gone).ShouldBe(Head + "--filter-class N.Kept");
        // Its method kind stays, so the only class value is not taken away: dropping it would widen the run.
        Without(Head + "--filter-class N.Gone --filter-method N.Kept.*", gone).ShouldBe(Head + "--filter-class N.Gone --filter-method N.Kept.*");
        Without(Head + "--filter-class N.Gone", gone).ShouldBe(Head + "--filter-trait Category=Invariant");
        Without(Head + "--filter-class N.Gone", Gone(("--filter-class N.Gone", ["N.One", "N.Two"]))).ShouldBe(Head + "--filter-class N.One N.Two");
    }

    // A removed line that starts with dashes, an added file, a deleted one, and one whose name has a space (git writes a tab after it).
    [Fact]
    public void TheOldTextOfEveryChangedFileIsReadFromOneDiff()
    {
        const string diff = """
            diff --git a/T/A.cs b/T/A.cs
            index 1..2 100644
            --- a/T/A.cs
            +++ b/T/A.cs
            @@ -1,3 +1,3 @@
             one
            --- two
            +++ 2
             three
            diff --git a/T/New.cs b/T/New.cs
            new file mode 100644
            --- /dev/null
            +++ b/T/New.cs
            @@ -0,0 +1 @@
            +new
            diff --git a/T/My Old.cs b/T/My Old.cs
            deleted file mode 100644
            --- a/T/My Old.cs<tab>
            +++ /dev/null
            @@ -1 +0,0 @@
            -old
            \ No newline at end of file

            """;

        FilterTerms.OldSides(diff.ReplaceLineEndings("\n").Replace("<tab>", "\t", StringComparison.Ordinal)).ShouldNotBeNull()
            .ShouldBe([("T/A.cs", "one\n-- two\nthree\n"), ("T/New.cs", null), ("T/My Old.cs", "old\n")]);
        FilterTerms.OldSides("").ShouldNotBeNull().ShouldBeEmpty();
        FilterTerms.OldSides("diff --git \"a/\\t.cs\" \"b/\\t.cs\"\n--- \"a/\\t.cs\"\n").ShouldBeNull();
    }

    [Fact]
    public void AnExpressionThatCannotBeRewrittenIsLeftAsItIs()
    {
        var segment = Head + "--filter \"Name~Gone'x|Name~Gone\"";

        Without(segment, Gone(("Name~Gone", []))).ShouldBe(segment);
    }
}
