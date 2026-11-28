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
        await PrOpenNextLegPlanned();
        _github.ArmedUnknown = true;
        var until = _clock.GetUtcNow().AddMinutes(25);
        _budget.Refused(until);

        await _legs.AdvanceAllAsync(Ct);
        L("render").State.ShouldBe(LegState.Planned);
        StepCards().ShouldBeEmpty();
        var asked = ArmedReads();

        // Swept again before the end: the armed read is not asked, and a second miss would have rung.
        await _legs.AdvanceAllAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _legs.AdvanceAllAsync(Ct);
        L("render").State.ShouldBe(LegState.Planned);
        StepCards().ShouldBeEmpty();
        ArmedReads().ShouldBe(asked);

        // GitHub answers again and the pause passes: the next sweep starts the leg.
        _github.ArmedUnknown = false;
        _clock.Advance(TimeSpan.FromMinutes(16));
        _budget.Observe(4000, 5000, _clock.GetUtcNow().AddMinutes(50));
        await _legs.AdvanceAllAsync(Ct);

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

    // The unread-head review: every leg done, the PR open, its review read an older head, so the sweep pushes the plane's head first and the push guard meets the pause.
    [Fact]
    public async Task AnUnreadHeadPushMetByThePauseRingsNothingWaitsForTheEndAndPushesAndStartsTheReviewerOnceItHasPassed()
    {
        await PrOpenNextLegPlanned();
        _state.PutLeg(L("render") with { State = LegState.Done });
        _github.ArmedUnknown = true;
        var until = _clock.GetUtcNow().AddMinutes(25);
        _budget.Refused(until);
        var started = _workers.Started.Count;

        await _legs.AdvanceAllAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _legs.AdvanceAllAsync(Ct);

        StepCards().ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started);
        var asked = ArmedReads();

        // Past the end, GitHub answering: the push is made and the reviewer starts.
        _github.ArmedUnknown = false;
        _clock.Advance(TimeSpan.FromMinutes(16));
        _budget.Observe(4000, 5000, _clock.GetUtcNow().AddMinutes(50));
        await _legs.AdvanceAllAsync(Ct);

        await _legs.WhenNotStartingAsync("TIA1", TimeSpan.FromMinutes(5), Ct);
        ArmedReads().ShouldBeGreaterThan(asked);
        StepCards().ShouldBeEmpty();
        var probe = await _legs.RunAsync(new CommandRequest { Verb = Verbs.StartReview, Target = Verbs.FlightTarget("TIA1"), Args = [LegCommander.UnreadHeadArg], Who = "node" }, Ct);
        (probe.Error ?? "ok").ShouldBe("ok");
        _workers.Started.Count.ShouldBeGreaterThan(started);
    }
}
