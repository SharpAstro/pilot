using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// An open-pr GitHub's rate limit refused waits for the reset and rings nobody (#1419, PIL1400's c31803), and one helper reads GitHub's
/// rate-limit text for every reader. Driven through AdvanceAllAsync, in memory, with a shifted clock.
/// </summary>
public sealed class GitHubPauseOpenPrTests : ReviewTestsBase
{
    private const string Plain = "gh could not open flight/PIL1400's PR: GraphQL: API rate limit already exceeded for user ID 2624915.";

    private readonly GhBudget _budget;

    public GitHubPauseOpenPrTests()
    {
        _budget = new GhBudget(_clock);
        _legs.GhBudget = _budget;
    }

    private CardRow[] StepCards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind)];

    // The node advances, so the finished last leg's next step (opening the PR) runs at once, and GitHub answers it as the test says.
    private async Task<string> EveryLegDoneNoPr(Exception createThrows)
    {
        var flight = await NewFlight("401", "parser");
        NodeAdvances();
        _github.CreateThrows = createThrows;
        await Fly(flight, "parser");
        _state.Flights().Single(f => f.Code == flight.Code).PullRequest.ShouldBeNull();
        return flight.Code;
    }

    [Fact]
    public async Task ARateLimitedExceptionWaitsForTheResetRingsNothingAndOpensOnTheFirstSweepPastIt()
    {
        var reset = _clock.GetUtcNow().AddMinutes(25);
        var code = await EveryLegDoneNoPr(new RateLimitedException("gh could not open flight/x's PR: API rate limit already exceeded", reset));

        // The step already asked once, as the leg finished; no sweep before the reset asks again.
        var asked = _github.CreateAttempts;
        asked.ShouldBe(1);
        await _legs.AdvanceAllAsync(Ct);
        StepCards().ShouldBeEmpty();
        _github.CreateAttempts.ShouldBe(asked);

        await _legs.AdvanceAllAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _legs.AdvanceAllAsync(Ct);
        _github.CreateAttempts.ShouldBe(asked);
        _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind).ShouldBeEmpty();
        F(code).PullRequest.ShouldBeNull();

        _github.CreateThrows = null;
        _clock.Advance(TimeSpan.FromMinutes(16));
        await _legs.AdvanceAllAsync(Ct);
        _github.CreateAttempts.ShouldBeGreaterThan(asked);
        _github.Created.ShouldNotBeEmpty();
        F(code).PullRequest.ShouldNotBeNull();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task ThePlainTextGhGaveIsHeldTheSameWayWithNoCard()
    {
        var code = await EveryLegDoneNoPr(new FlightException(Plain));

        var asked = _github.CreateAttempts;
        asked.ShouldBe(1);
        await _legs.AdvanceAllAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);
        StepCards().ShouldBeEmpty();
        F(code).PullRequest.ShouldBeNull();
        _github.CreateAttempts.ShouldBe(asked);

        _github.CreateThrows = null;
        _clock.Advance(GhBudget.UnknownReset + TimeSpan.FromMinutes(1));
        await _legs.AdvanceAllAsync(Ct);
        F(code).PullRequest.ShouldNotBeNull();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnotherRefusalRingsAtTheSecondMissAsBefore()
    {
        var code = await EveryLegDoneNoPr(new FlightException("gh could not open flight/x's PR: head branch is behind its base"));
        StepCards().ShouldBeEmpty();
        await _legs.AdvanceAllAsync(Ct);
        StepCards().ShouldHaveSingleItem().Title.ShouldBe($"{code} could not open its PR");
    }

    [Theory]
    [InlineData("GraphQL: API rate limit already exceeded for user ID 2624915.")]
    [InlineData("HTTP 403: API rate limit exceeded for user ID 1 (https://api.github.com/x)")]
    [InlineData("You have exceeded a secondary rate limit. Please wait a few minutes")]
    [InlineData("GraphQL: secondary rate limit; pilot asks GitHub nothing more until 12:00Z")]
    [InlineData("GraphQL: API rate limit already exceeded; pilot asks GitHub nothing more until 12:00Z")]
    [InlineData("gh could not merge #5: GraphQL: Rate limit exceeded")]
    public void TheHelperReadsEveryTextOfGitHubsLimit(string said)
    {
        GhBudget.IsRefusal(said).ShouldBeTrue();
        MergeAnswers.Classify(1, "", said).Kind.ShouldBe(MergeAnswerKind.RateLimited);
    }

    [Theory]
    [InlineData("head branch is behind its base")]
    [InlineData("GraphQL: Could not resolve to a PullRequest")]
    [InlineData("")]
    public void TheHelperReadsNoLimitInOtherTexts(string said) => GhBudget.IsRefusal(said).ShouldBeFalse();
}
