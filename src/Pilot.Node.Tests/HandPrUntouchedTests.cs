using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A hand PR is also held when the fixer's push changed none of the files its round's blocking findings name (pilot #1936,
/// <see cref="ReviewConvergence.HoldKind.Untouched"/>), as a flight is: the node reads that from the push and puts it on the next review's round.
/// Every finding here names README.md, which <c>FixerPushes</c> changes by default, as a real fix does.
/// </summary>
public sealed class HandPrUntouchedTests : PrFixTestsBase
{
    private CardRow[] OpenCapped() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixCappedKind)];

    [Fact]
    public async Task APushTouchingNoNamedFileRingsWithTheUntouchedReasonInTheTitle()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");

        await Round(FixerPushes("elsewhere", "other.txt"), "changes", "README.md:1 second problem");

        Row.Rounds.ShouldNotBeNull().Last().FixUntouched.ShouldBe(true);
        Fixers.Length.ShouldBe(1, "no second fixer starts");
        OpenCapped().ShouldHaveSingleItem().Title.ShouldContain("the last fix changed none of the files named");
    }

    [Fact]
    public async Task AChangesRoundWithNoBlockingFindingSaysNothingAboutWhatThePushTouched()
    {
        await Review("acme/widget#7", "changes", "README.md:1 Not blocking. first nit");

        await Round(FixerPushes("elsewhere", "other.txt"), "changes", "README.md:1 second problem");

        Row.Rounds.ShouldNotBeNull().Last().FixUntouched.ShouldBeNull();
        OpenCapped().ShouldBeEmpty();
        Fixers.Length.ShouldBe(2);
    }

    [Fact]
    public async Task APushTouchingANamedFileStartsTheNextFixerWithNoCard()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");

        await Round(FixerPushes("the fix"), "changes", "README.md:1 second problem");

        Row.Rounds.ShouldNotBeNull().Last().FixUntouched.ShouldBe(false);
        Fixers.Length.ShouldBe(2);
        OpenCapped().ShouldBeEmpty();
    }

    [Fact]
    public async Task APushTouchingOnlyTheTestFileOfANamedFileCountsAsTouched()
    {
        await Review("acme/widget#7", "changes", "src/Foo.cs:3 first problem");

        await Round(FixerPushes("the test", "FooTests.cs"), "changes", "src/Foo.cs:3 second problem");

        Row.Rounds.ShouldNotBeNull().Last().FixUntouched.ShouldBe(false);
        Fixers.Length.ShouldBe(2);
        OpenCapped().ShouldBeEmpty();
    }

    [Fact]
    public async Task APushTouchingAFileNamedAfterANamedTypeCountsAsTouched()
    {
        await Review("acme/widget#7", "changes", "src/A.cs:3 `LegCommander` is wrong");

        await Round(FixerPushes("the type", "LegCommander.Review.cs"), "changes", "src/A.cs:3 `LegCommander` is still wrong");

        Row.Rounds.ShouldNotBeNull().Last().FixUntouched.ShouldBe(false);
        Fixers.Length.ShouldBe(2);
        OpenCapped().ShouldBeEmpty();
    }

    [Fact]
    public async Task AHeadSomeoneElseMovedLeavesTheRoundsAnswerNullAndHoldsNothing()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");
        _state.PutSession(FixerSession(SessionState.Working));
        var moved = SomeoneElsePushes("the author rebuilt the branch");

        await _reviews.SweepAsync(Ct);
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.Head.ShouldBe(moved);
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "changes", AnswersOf(Row) + "Round report.", "README.md:1 second problem")).Error.ShouldBeNull();

        Row.Rounds.ShouldNotBeNull().Last().FixUntouched.ShouldBeNull();
        OpenCapped().ShouldBeEmpty();
    }

    [Fact]
    public async Task AReviewStartedByHandLeavesTheRoundsAnswerNullAndHoldsNothing()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "changes", AnswersOf(Row) + "Round report.", "README.md:1 second problem")).Error.ShouldBeNull();

        Row.Rounds.ShouldNotBeNull().Last().FixUntouched.ShouldBeNull();
        OpenCapped().ShouldBeEmpty();
    }

    [Fact]
    public async Task AllowOneMoreFixRoundAfterAnUntouchedHoldStartsExactlyOneFixer()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");
        await Round(FixerPushes("elsewhere", "other.txt"), "changes", "README.md:1 second problem");
        OpenCapped().ShouldHaveSingleItem();
        var before = Fixers.Length;

        (await Run(Verbs.AllowRound, "acme/widget#7", "controller", "the person allowed one more fix round")).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(before + 1);
        OpenCapped().ShouldBeEmpty();
        (await Run(Verbs.AllowRound, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("nothing to allow");
        Fixers.Length.ShouldBe(before + 1);
    }
}
