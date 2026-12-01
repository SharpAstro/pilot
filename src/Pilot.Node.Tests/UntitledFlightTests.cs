using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1401: a flight made while its issue's title could not be read (PIL1391, whose PR and commit on main read "issue #1391") is made
/// untitled, and asks for the title again before its PR opens, so the PR and the commit it lands as carry it. In memory, the node advancing.
/// </summary>
public sealed class UntitledFlightTests : ReviewTestsBase
{
    private const string Refused = "GraphQL: API rate limit already exceeded for user ID 2624915.";

    private async Task<FlightRow> MadeWhileTheTitleCannotBeRead()
    {
        _github.Issues[402] = "Moons of Jupiter";
        _github.IssueTitleFails = Refused;
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", "402")).Ok.ShouldBeTrue();
        var flight = _state.Flights().Single(f => f.Issue == 402);
        flight.Title.ShouldBeNullOrEmpty();
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", "name=parser", "goal=Do it", "done-when=It is done", "item=The step")).Ok.ShouldBeTrue();
        NodeAdvances();
        return flight;
    }

    [Fact]
    public async Task AFlightMadeWhileItsTitleCouldNotBeReadAsksAgainBeforeItsPrAndThePrCarriesTheIssuesTitle()
    {
        var flight = await MadeWhileTheTitleCannotBeRead();
        _github.IssueTitleFails = null;

        await Fly(flight, "parser");

        _github.Created.ShouldHaveSingleItem().Title.ShouldBe($"{flight.Code}: Moons of Jupiter");
        F(flight.Code).Title.ShouldBe("Moons of Jupiter");
    }

    [Fact]
    public async Task ASecondReadThatFailsLeavesThePrNamedByItsIssueAsBefore()
    {
        var flight = await MadeWhileTheTitleCannotBeRead();

        await Fly(flight, "parser");

        _github.Created.ShouldHaveSingleItem().Title.ShouldBe($"{flight.Code}: issue #402");
        F(flight.Code).PullRequest.ShouldNotBeNull();
    }

    [Fact]
    public async Task AnIssueWithNoTitleIsNoFailureAndItsFlightIsMadeAsBefore()
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", "403")).Ok.ShouldBeTrue();

        _state.Flights().Single(f => f.Issue == 403).Title.ShouldBeNullOrEmpty();
    }
}
