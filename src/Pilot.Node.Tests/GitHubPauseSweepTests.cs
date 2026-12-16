using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The next-step sweep keeps a step GitHub's pause refused pending and takes it once the pause is over, with no card (PIL1438, PIL1406):
/// a start-leg met by the pause, and the unread-head review's push met by it. A refusal GitHub gives with the pause over still rings at its
/// second miss. Driven through AdvanceAllAsync, in memory.
/// </summary>
public sealed class GitHubPauseSweepTests : LegCommanderTestsBase
{
    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string PrUrl = "https://github.com/x/tianwen/pull/63";

    private readonly GhBudget _budget;

    public GitHubPauseSweepTests()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        _budget = new GhBudget(_clock);
        _legs.GhBudget = _budget;
    }

    private CardRow[] StepCards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind)];

    private int ArmedReads() => _github.Reads.Where(r => r.Key.Call == nameof(IGitHub.AutoMergeArmedAsync)).Sum(r => r.Value);

    // PIL1406's: the parser leg is done, its PR #63 open and reviewed, and the render leg planned next.
    private async Task PrOpenNextLegPlanned()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        _state.PutFlight(_state.Flights().Single() with
        {
            PullRequest = 63, PullRequestUrl = PrUrl,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", ReviewedHead = PrHead, StartedAt = DateTimeOffset.UtcNow },
        });
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: PrHead, url: PrUrl);
    }

    [Fact]
    public async Task AStartMetByThePauseRingsNothingIsNotAskedAgainBeforeTheEndAndRunsOnTheFirstSweepPastIt()
    {
        // The budget is free, so the guard reads and disarms; the disarm meets GitHub's limit. Only the sweep's own hold keeps the step
        // from being asked again (a held budget would refuse before any call and could not tell the hold from the guard).
        await PrOpenNextLegPlanned();
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));
        var until = _clock.GetUtcNow().AddMinutes(25);
        _github.DisarmFailure = new RateLimitedException("gh could not turn auto-merge off on #63: API rate limit exceeded", until);
        _budget.HeldUntil().ShouldBeNull();

        await _legs.AdvanceAllAsync(Ct);
        L("render").State.ShouldBe(LegState.Planned);
        StepCards().ShouldBeEmpty();
        var reads = ArmedReads();
        var disarms = _github.DisarmAttempts;
        reads.ShouldBeGreaterThan(0);
        disarms.ShouldBeGreaterThan(0);

        // Swept again before the end: neither the armed read nor the disarm is asked again, and nothing rings.
        await _legs.AdvanceAllAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _legs.AdvanceAllAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(14));
        await _legs.AdvanceAllAsync(Ct);
        L("render").State.ShouldBe(LegState.Planned);
        StepCards().ShouldBeEmpty();
        ArmedReads().ShouldBe(reads);
        _github.DisarmAttempts.ShouldBe(disarms);

        // GitHub answers again and the pause passes: the first sweep past it asks, disarms and starts the leg.
        _github.DisarmFailure = null;
        _clock.Advance(TimeSpan.FromMinutes(2));
        await _legs.AdvanceAllAsync(Ct);

        ArmedReads().ShouldBeGreaterThan(reads);
        _github.DisarmAttempts.ShouldBeGreaterThan(disarms);
        (L("render").State != LegState.Planned || L("render").Validation != LegValidation.None).ShouldBeTrue();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AStartRefusedByGitHubWithThePauseOverStillRingsAtItsSecondMiss()
    {
        await PrOpenNextLegPlanned();
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));
        _github.DisarmFails = "no way";

        await _legs.AdvanceAllAsync(Ct);
        StepCards().ShouldBeEmpty();
        L("render").State.ShouldBe(LegState.Planned);

        await _legs.AdvanceAllAsync(Ct);
        var card = StepCards().ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("will not try again by itself");
    }

}

/// <summary>
/// The unread-head review (PIL1438): every leg done, the PR open, its review read an older head, so the sweep pushes the plane's head first and
/// the push guard meets GitHub's pause. On a git with an origin, so the push after the pause is a real push of the model.
/// </summary>
public sealed class GitHubPauseSweepTestsOfTheUnreadHeadReview : ReviewTestsBase
{
    private CardRow[] StepCards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind)];

    [Fact]
    public async Task AnUnreadHeadPushMetByThePauseRingsNothingWaitsForTheEndAndPushesAndStartsTheReviewerOnceItHasPassed()
    {
        var budget = new GhBudget(_clock);
        _legs.GhBudget = budget;
        var flight = await NewFlight("401", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        var code = flight.Code;
        _state.PutLeg(_state.Legs(code).Single() with { ReviewGoArounds = LegCommander.MaxReviewGoArounds });
        (await Run(Verbs.Review, $"flight/{code}", Reviewer(code), "changes", "fix it")).Ok.ShouldBeTrue();
        NodeAdvances();
        var read = Git(flight.Worktree, "rev-parse", "HEAD");
        _state.PutFlight(F(code) with { Review = F(code).Review.ShouldNotBeNull() with { ReviewedHead = read } });
        File.WriteAllText(Path.Combine(flight.Worktree, "later.txt"), "more\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "later");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        head.ShouldNotBe(read);

        _github.ArmedUnknown = true;
        budget.Refused(_clock.GetUtcNow().AddMinutes(25));
        var started = _workers.Started.Count;

        await _legs.AdvanceAllAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _legs.AdvanceAllAsync(Ct);

        StepCards().ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started);
        F(code).Review.ShouldNotBeNull().ReviewedHead.ShouldBe(read);

        // Past the end, GitHub answering: the head is pushed and the reviewer starts.
        _github.ArmedUnknown = false;
        _clock.Advance(TimeSpan.FromMinutes(16));
        budget.Observe(4000, 5000, _clock.GetUtcNow().AddMinutes(50));
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, code);

        StepCards().ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started + 1);
        F(code).Review.ShouldNotBeNull().ReviewedHead.ShouldBe(head);
    }
}
