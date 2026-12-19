using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1107: the PR's ring after the fix cap says how many review rounds the PR has had in all and lists every point in three groups,
/// and 'Allow one more fix round' gives exactly one more fixer; the hold rings again when its reason shows again.
/// </summary>
public sealed class RingCountTests : PrFixTestsBase
{
    private Task<CardRow> CappedAsync() => RegressedAsync();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ThePrRingTitlesTheRoundsInAllAndListsThePointsInThreeGroups()
    {
        var ring = await CappedAsync();

        ring.Kind.ShouldBe(PrReviews.FixCappedKind);
        ring.Title.ShouldContain("4 rounds");
        ring.Title.ShouldContain("point R2.1 came back");
        var detail = ring.Detail.ShouldNotBeNull();
        detail.ShouldContain("Held because point R2.1 was answered addressed in an earlier round");
        detail.ShouldContain("Points after 4 rounds:");
        detail.ShouldContain("Addressed (1):");
        detail.ShouldContain("(where: README.md:1)");
        detail.ShouldContain("Left with a reason (1):");
        detail.ShouldContain("(reason: the owner decides the wording)");
        detail.ShouldContain("Not addressed (");
        detail.ShouldContain("first problem");
        detail.ShouldContain("fourth problem");
        ring.Summary.ShouldNotBeNull().ShouldContain("4 rounds of review");
        ring.Summary.ShouldContain("point R2.1 was answered addressed");
        ring.Choices.ShouldContain(c => c.Label == "Allow one more fix round" && c.Verb == Verbs.AllowRound && c.Target == "pr/acme/widget#7");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AllowingOneMoreFixRoundStartsExactlyOneFixerAndTheSameReasonInTheNextRoundRingsAgain()
    {
        await CappedAsync();

        (await Run(Verbs.AllowRound, "acme/widget#7", "controller", "the person allowed one more fix round")).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(4);
        Row.FixRound.ShouldBe(4);
        Row.FixRoundsAllowed.ShouldBe(4);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixCappedKind);
        // A second press is refused: the fixer is on, and one round was all that was allowed.
        (await Run(Verbs.AllowRound, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("nothing to allow");
        Fixers.Length.ShouldBe(4);

        // The fourth fixer pushes and the review still asks for changes: the cap rings again, with five rounds in all.
        var head = FixerPushes("four");
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        await RegressAgainAsync("README.md:1 fifth problem");
        Fixers.Length.ShouldBe(4);
        var again = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixCappedKind).ShouldHaveSingleItem();
        again.Title.ShouldContain("5 rounds");
        again.Title.ShouldContain("point R1.1 came back");
        again.Summary.ShouldNotBeNull().ShouldContain("4 of its 4 fix rounds pushed");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AllowingOnAPrThatIsNotHeldIsRefused()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");

        (await Run(Verbs.AllowRound, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("nothing to allow");
    }
}
