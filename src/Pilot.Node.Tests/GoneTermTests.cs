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

    [Fact]
    public void AnExpressionThatCannotBeRewrittenIsLeftAsItIs()
    {
        var segment = Head + "--filter \"Name~Gone'x|Name~Gone\"";

        Without(segment, Gone(("Name~Gone", []))).ShouldBe(segment);
    }
}
