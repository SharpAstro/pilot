using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A step latched for a real refusal no longer keeps other flights of its repo waiting behind it, a step taken by hand lifts the latch, and a
/// leg start that admission would make wait asks admission before it reads GitHub (#1934). One flight per repo is on; in memory, no process.
/// </summary>
public sealed class LatchedStepTests : LegCommanderTestsBase
{
    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string PrUrl = "https://github.com/x/tianwen/pull/63";
    private const string Refused = "HTTP 500: Internal Server Error (https://api.github.com/graphql)";

    public LatchedStepTests()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "worker-range", ["opus"]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(settings);
        _legs.GhBudget = new GhBudget(_clock);
        _legs.GitHubReach = new GitHubReach(_clock);
    }

    private FlightRow Tia1() => _state.Flights().Single(f => f.Code == "TIA1");

    private LegRow Render() => L("render");

    // TIA1's: the flight that held the repo (TIA3) is sent its own next step by the sweep once released, and the fake refuses that too.
    private CardRow[] StepCards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind && c.Subject == "flight/TIA1")];

    // PIL1776's: the parser leg is done, its PR #63 open and reviewed, and the render leg planned next.
    private async Task PrOpenNextLegPlanned()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        // A leg after an earlier one is validated before it starts; this one is, so a start goes to the worker.
        _state.PutLeg(L("render") with { Validation = LegValidation.Go });
        _state.PutFlight(Tia1() with
        {
            PullRequest = 63, PullRequestUrl = PrUrl,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", ReviewedHead = PrHead, StartedAt = DateTimeOffset.UtcNow },
        });
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: PrHead, url: PrUrl);
    }

    private async Task<string> OtherFlight(int issue, string leg)
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [issue.ToString(), "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        var code = $"TIA{issue}";
        (await Leg(Verbs.PlanLeg, $"flight/{code}", $"name={leg}", "goal=Do it", "done-when=It is done")).Ok.ShouldBeTrue();
        return code;
    }

    private LegRow LegOf(string code, string name) => _state.Legs(code).Single(l => l.Name == name);

    // The flight's leg flies in the repo: a Flying leg with a worker holds it.
    private void Holds(string code, string leg) =>
        _state.PutLeg(LegOf(code, leg) with { State = LegState.Flying, Worker = $"du1-{code.ToLowerInvariant()}-{leg}", StartedAt = DateTimeOffset.UtcNow });

    private void Releases(string code, string leg) =>
        _state.PutLeg(LegOf(code, leg) with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });

    // One sweep, with the armed read a start's take-back asks first (each ask uses one).
    private async Task Sweep()
    {
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));
        await _legs.AdvanceAllAsync(Ct);
    }

    private int GitHubReads() =>
        _github.Reads.Where(r => r.Key.Call is nameof(IGitHub.PullRequestAsync) or nameof(IGitHub.MergeQueueAsync) or nameof(IGitHub.AutoMergeArmedAsync))
            .Sum(r => r.Value);

    // TIA1's render start refused for real at two sweeps: latched, one card.
    private async Task LatchTia1()
    {
        await PrOpenNextLegPlanned();
        _github.DisarmFails = Refused;
        await Sweep();
        await Sweep();
        _legs.LatchedOf("TIA1").ShouldNotBeNull();
        StepCards().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFlightWhoseStepIsLatchedWhileItWaitedForTheRepoIsRankedNoMoreAndTheNextFlightStartsAtTheFollowingSweepWithTheRingOpen()
    {
        await PrOpenNextLegPlanned();
        var two = await OtherFlight(2, "two");
        var three = await OtherFlight(3, "three");
        Holds(three, "three");

        // Both wait for the repo TIA3 holds; TIA1 is first in line.
        await _legs.AdvanceAllAsync(Ct);
        Render().Queued.ShouldNotBeNull();
        LegOf(two, "two").Queued.ShouldNotBeNull();

        Releases(three, "three");
        _github.DisarmFails = Refused;
        await Sweep();
        await Sweep();
        _legs.LatchedOf("TIA1").ShouldNotBeNull();
        var card = StepCards().ShouldHaveSingleItem();

        // The latch ends its wait: admission reads TIA1 as ready no more, on the leg and on the flight.
        Render().Queued.ShouldBeNull();
        Render().QueuedAt.ShouldBeNull();
        Tia1().Queued.ShouldBeNull();
        Tia1().QueuedBehind.ShouldBeNull();

        await Sweep();

        _workers.Started.ShouldContain(w => w.Name == "du1-tia2-two");
        LegOf(two, "two").State.ShouldBe(LegState.Flying);
        Render().Queued.ShouldBeNull();
        Tia1().Queued.ShouldBeNull();
        _state.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task TheLatchNamesTheVerbAsWellAsTheTargetSoAnOpenPrAndAStartReviewOfTheSameFlightAreNotTheSameStep()
    {
        await LatchTia1();

        var key = _legs.LatchedOf("TIA1").ShouldNotBeNull();
        key.ShouldStartWith($"failed {Verbs.StartLeg} ");
        key.ShouldContain(Verbs.LegTarget("TIA1", "render"));
    }

    [Fact]
    public async Task ALatchedFlightIsNotQueuedAgainBySweepsThatFollow()
    {
        await LatchTia1();

        for (var i = 0; i < 3; i++)
        {
            await Sweep();
        }

        Render().Queued.ShouldBeNull();
        Tia1().Queued.ShouldBeNull();
        Tia1().QueuedSince.ShouldBeNull();
        StepCards().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AStartByHandThatGoesThroughLiftsTheLatchAndTheNotedMiss()
    {
        await LatchTia1();
        _github.DisarmFails = null;
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "render"))).Ok.ShouldBeTrue();

        _legs.LatchedOf("TIA1").ShouldBeNull();
        _legs.MissedOnceOf("TIA1").ShouldBeNull();
        Render().State.ShouldBe(LegState.Flying);
    }

    [Fact]
    public async Task AStartByHandThatHasToWaitForTheRepoLiftsTheLatchTooAndTheSweepTakesItOnceItsTurnComes()
    {
        await LatchTia1();
        _github.DisarmFails = null;
        var three = await OtherFlight(3, "three");
        Holds(three, "three");

        (await Leg(Verbs.StartLeg, Verbs.LegTarget("TIA1", "render"))).Ok.ShouldBeTrue();

        _legs.LatchedOf("TIA1").ShouldBeNull();
        _legs.MissedOnceOf("TIA1").ShouldBeNull();
        Render().State.ShouldBe(LegState.Planned);
        Render().Queued.ShouldNotBeNull().ShouldContain("waiting for the repo");

        Releases(three, "three");
        await Sweep();

        Render().State.ShouldBe(LegState.Flying);
        Render().Queued.ShouldBeNull();
    }

    [Fact]
    public async Task AFlightWithAnOpenPrThatWaitsForItsRepoReadsNothingFromGitHubOverSeveralSweepsAndStartsWhenTheRepoIsFreeItsMergeTakenBackFirst()
    {
        await PrOpenNextLegPlanned();
        var three = await OtherFlight(3, "three");
        Holds(three, "three");

        for (var i = 0; i < 4; i++)
        {
            await _legs.AdvanceAllAsync(Ct);
        }

        GitHubReads().ShouldBe(0);
        Render().State.ShouldBe(LegState.Planned);
        Render().Queued.ShouldNotBeNull().ShouldContain("waiting for the repo");

        Releases(three, "three");
        await Sweep();

        _github.AutoMergeDisarmed.ShouldNotBeEmpty();
        Render().State.ShouldBe(LegState.Flying);
        Render().Queued.ShouldBeNull();
    }

    [Fact]
    public async Task AFlightWhoseMergeIsKnownArmedHasItTakenBackBeforeItWaits()
    {
        await PrOpenNextLegPlanned();
        _state.PutPullRequests(new PullRequestsRow
        {
            ReadAt = _clock.GetUtcNow(),
            PullRequests =
            [
                new PullRequestRow
                {
                    Repo = "x/tianwen", Number = 63, Title = "PR 63", Url = PrUrl, Head = "flight/tia1", Kind = PullRequestKind.Armed,
                    Label = "Auto-merge on", AutoMerge = true, Flight = "TIA1",
                },
            ],
        });
        var three = await OtherFlight(3, "three");
        Holds(three, "three");

        await Sweep();

        _github.AutoMergeDisarmed.ShouldNotBeEmpty();
        Render().State.ShouldBe(LegState.Planned);
        Render().Queued.ShouldNotBeNull().ShouldContain("waiting for the repo");
    }
}
