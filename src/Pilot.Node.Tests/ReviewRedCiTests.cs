using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1351: three flights' reviews passed heads that every CI run had failed, and their PRs read <c>pilot: passed</c>. A reviewer's pass is
/// refused while the PR's checks are failing, naming the failed check; changes go through, and a pass does once CI is green.
/// </summary>
public sealed class ReviewRedCiTests : ReviewTestsBase
{
    [Fact]
    public async Task AReviewersPassIsRefusedWhileThePrsCiIsRedAndGoesThroughOnceItIsGreen()
    {
        var flight = await NewFlight("1351", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 9, 9, "build (windows-latest, win-x64)", "https://github.com/o/r/actions/runs/1/job/2");

        var refused = await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.");

        refused.Error.ShouldNotBeNull().ShouldContain("has CI failing (build (windows-latest, win-x64), https://github.com/o/r/actions/runs/1/job/2)");
        refused.Error.ShouldContain("a pass waits for green CI");
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);

        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.")).Error.ShouldBeNull();
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
    }

    [Fact]
    public async Task ChecksStillRunningAreNoRefusalTheMergeWaitsForGreenByItself()
    {
        var flight = await NewFlight("1352", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending);

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.")).Error.ShouldBeNull();
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
    }

    [Fact]
    public async Task ThePilotReviewStatusAloneIsNoRedCiSoTheNextReviewOnTheSameHeadCanPass()
    {
        // pilot #1897: the changes review left pilot/review failed on this head, and the leg's round needed no commit.
        var flight = await NewFlight("1897", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        _github.Summary = GhAnswers.ChecksWithStatus(("fail", PilotMarks.StatusContext), ("pass", "build"));

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.")).Error.ShouldBeNull();
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
    }

    [Fact]
    public async Task ACiCheckBesideThePilotReviewStatusStillRefusesThePassAndIsNamed()
    {
        var flight = await NewFlight("1898", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        _github.Summary = GhAnswers.ChecksWithStatus(("fail", PilotMarks.StatusContext), ("fail", "build (linux)"));

        var refused = await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.");

        refused.Error.ShouldNotBeNull().ShouldContain("has CI failing (build (linux)");
    }
}
