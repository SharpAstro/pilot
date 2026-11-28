using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The guards a new leg or a push goes through (TakeMergeBackAsync, EnsureNotArmedAsync, EnsureNotQueuedAsync) read GitHub's pause as the
/// pause: a refusal with <see cref="RefusalWays.RateLimited"/> naming when it ends, never "may be armed ... switch it off on the PR page"
/// (PIL1438, PIL1406). With GitHub answering, a disarm it refuses keeps its refusal and words. In memory, no process.
/// </summary>
public sealed class GitHubPauseGuardTests : LegCommanderTestsBase
{
    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string PrUrl = "https://github.com/x/tianwen/pull/63";

    private readonly GhBudget _budget;

    public GitHubPauseGuardTests()
    {
        _legs.Models = new RoleModels(null);
        // Its own budget, so a hold set here does not leak into the tests beside it through the shared one.
        _budget = new GhBudget(_clock);
        _legs.GhBudget = _budget;
    }

    private DateTimeOffset HoldUntil()
    {
        var until = _clock.GetUtcNow().AddMinutes(25);
        _budget.Refused(until);
        _budget.HeldUntil().ShouldNotBeNull();
        return until;
    }

    private static string Clock(DateTimeOffset at) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{at.UtcDateTime:HH:mm}Z");

    // PIL1406's: the parser leg is done, its PR #63 open and reviewed, and the render leg planned next.
    private async Task<FlightRow> PrOpenNextLegPlanned()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        _state.PutFlight(_state.Flights().Single() with
        {
            PullRequest = 63, PullRequestUrl = PrUrl,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", ReviewedHead = PrHead, StartedAt = DateTimeOffset.UtcNow },
        });
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: PrHead, url: PrUrl);
        return _state.Flights().Single();
    }

    private void AssertPaused(CommandResult result, DateTimeOffset until)
    {
        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.RateLimited);
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain(Clock(until));
        said.ShouldNotContain("switch it off");
        said.ShouldNotContain("on the PR page");
        _github.AutoMergeDisarmed.ShouldBeEmpty();
        L("render").State.ShouldBe(LegState.Planned);
        _state.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AStartMetByTheHeldBudgetBeforeTheArmedReadIsRefusedAsThePauseAndStartsNothing()
    {
        await PrOpenNextLegPlanned();
        _github.ArmedUnknown = true;
        var until = HoldUntil();

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        AssertPaused(result, until);
    }

    [Fact]
    public async Task ADisarmThatMeetsTheRateLimitIsTheSamePauseRefusalEvenThoughTheBudgetWasFreeAtTheRead()
    {
        await PrOpenNextLegPlanned();
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));
        var until = _clock.GetUtcNow().AddMinutes(40);
        _github.DisarmFailure = new RateLimitedException("gh could not turn auto-merge off on #63: API rate limit exceeded", until);

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.RateLimited);
        result.Error.ShouldNotBeNull().ShouldContain(Clock(until));
        result.Error.ShouldNotContain("switch it off");
        L("render").State.ShouldBe(LegState.Planned);
        _state.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AQueueReadUnknownWhileHeldIsRefusedAsThePauseAndNothingIsDequeued()
    {
        await PrOpenNextLegPlanned();
        // The budget turns held as the queue read comes back unknown: the read is the one that saw it.
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.MergeQueueAsync))
            {
                _budget.Refused(_clock.GetUtcNow().AddMinutes(25));
            }
            return Task.CompletedTask;
        };
        _github.Queue = null;

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.RateLimited);
        result.Error.ShouldNotBeNull().ShouldNotContain("remove it from the queue on the PR page");
        L("render").State.ShouldBe(LegState.Planned);
        _github.AutoMergeDisarmed.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithGitHubAnsweringAnArmedPrWhoseDisarmIsRefusedKeepsTodaysRefusalAndWords()
    {
        await PrOpenNextLegPlanned();
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));
        _github.DisarmFails = "no way";

        var result = await Leg(Verbs.StartLeg, "flight/TIA1/render");

        result.Ok.ShouldBeFalse();
        result.Way.ShouldNotBe(RefusalWays.RateLimited);
        result.Error.ShouldNotBeNull().ShouldContain("may be armed with GitHub's auto-merge");
        result.Error.ShouldContain("switch it off on the PR page");
        L("render").State.ShouldBe(LegState.Planned);
    }

    [Fact]
    public async Task APushMetByThePauseIsRefusedAsThePauseNamingItAndNothingIsPushed()
    {
        var flight = await PrOpenNextLegPlanned();
        _state.PutLeg(L("render") with { State = LegState.Done });
        _github.ArmedUnknown = true;
        var until = HoldUntil();
        var pushes = _github.AutoMergeDisarmed.Count;

        var result = await Leg(Verbs.OpenPr, Verbs.FlightTarget(flight.Code));

        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.RateLimited);
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain($"{flight.Branch} is not pushed");
        said.ShouldContain(Clock(until));
        said.ShouldNotContain("switch it off");
        _github.AutoMergeDisarmed.Count.ShouldBe(pushes);
    }
}
