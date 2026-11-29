using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1462: a merge that waits past the lock patience for the commander's lock is answered "queued" (Ok, no way, its real result in
/// <see cref="CommandResult.Later"/>). DE1's black box shows the pair for each case: DOT242 seq 1158354 (ok, no way) then 1158372 (rate limited,
/// 25 s later); DOT249 1162640 then 1162661 (37 s); DOT236 1178012 then 1178036 (5 s). The node read the first as Merge, recorded the decision, closed
/// the PR-ready card as merged and kept the head in the tried set, so the rate limit that followed never got its Wait decision and backoff.
/// These tests hold the commander's lock with a zero patience (a command that finds the lock busy is queued at once, no wall-clock wait),
/// let the merge be refused with GitHub's GraphQL rate limit and a reset once the lock is let go, and read what the node did with it.
/// </summary>
public sealed class QueuedMergeAnswerTests : ReviewTestsBase
{
    private const string Limit = "GraphQL: API rate limit already exceeded for user ID 1.";

    private PrChecks Checks(TimeProvider clock) => new(_state, _github, clock, _flights, _legs);

    private Func<int> MergeAnswerRateLimited(TimeProvider clock, TimeSpan resetIn)
    {
        var thrown = 0;
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.MergeAsync))
            {
                thrown++;
                throw new RateLimitedException($"gh could not merge #1: {Limit}", clock.GetUtcNow() + resetIn);
            }
            return Task.CompletedTask;
        };
        return () => thrown;
    }

    // Holds the lock, runs the look to the point where its merge waits for it (queued at once: the patience is zero), then lets the lock go.
    private async Task LookWhileTheLockIsHeldAsync(PrChecks checks)
    {
        _legs.LockPatience = TimeSpan.Zero;
        await _legs.Lock.WaitAsync(Verbs.Merge, "flight/other", Ct);
        var look = checks.LookAsync(Ct);
        await UntilAsync(() => _legs.Lock.Waiting == 1 || look.IsCompleted);
        look.IsCompleted.ShouldBeFalse("the look waits for the merge's real result, not the queued answer");
        _legs.Lock.Release();
        await look;
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        while (!done())
        {
            await Task.Delay(1, deadline.Token);
        }
    }

    private void QueuedThenRefused()
    {
        var queued = _state.Cards().Where(c => c.Kind == LockWait.QueuedKind).ShouldHaveSingleItem();
        queued.Title.ShouldContain("was refused after it waited for the lock");
    }

    private void NoMergeRecordedNoCardClosed(FlightRow flight)
    {
        _state.Decisions().Where(d => d.Subject == Verbs.FlightTarget(flight.Code) && d.Kind == DecisionKinds.Merge)
            .ShouldAllBe(d => d.Choice == "Wait");
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == LegCommander.PrReady);
        _state.Cards().Where(c => c.Kind != LockWait.QueuedKind).ShouldNotContain(c => c.Title.Contains("merged", StringComparison.OrdinalIgnoreCase));
        _state.Cards().ShouldNotContain(c => c.Kind == PrChecks.NodeMergeRefused);
    }

    [Fact]
    public async Task TheNodesMergeQueuedBehindTheLockThenRateLimitedIsAWaitAndIsAskedAgainAfterTheReset()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("95");
        var clock = new ShiftedClock();
        var thrown = MergeAnswerRateLimited(clock, TimeSpan.FromMinutes(30));
        var checks = Checks(clock);

        await LookWhileTheLockIsHeldAsync(checks);

        thrown().ShouldBe(1);
        QueuedThenRefused();
        var decision = _state.Decisions().Last(d => d.Subject == Verbs.FlightTarget(flight.Code) && d.Kind == DecisionKinds.Merge);
        decision.Choice.ShouldBe("Wait");
        decision.Reason.ShouldContain($"(try 1 of {PrChecks.PassingTriesBeforeRing})");
        NoMergeRecordedNoCardClosed(flight);

        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
    }

    [Fact]
    public async Task AnArmedMergeAtGreenQueuedBehindTheLockThenRateLimitedStaysArmedOnItsBackoff()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("96");
        _state.PutFlight(F(flight.Code) with { MergeWhenGreen = [_github.Pr!.Head, "squash", "", LegCommander.ArmedByRules] });
        var clock = new ShiftedClock();
        var thrown = MergeAnswerRateLimited(clock, TimeSpan.FromMinutes(30));
        var checks = Checks(clock);

        await LookWhileTheLockIsHeldAsync(checks);

        thrown().ShouldBeGreaterThanOrEqualTo(1);
        var asked = thrown();
        _state.Cards().Any(c => c.Kind == LegCommander.MergeFailed || c.Kind == PrChecks.MergeDropped || c.Kind == PrChecks.NodeMergeRefused).ShouldBeFalse();
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == LegCommander.PrReady);
        _state.Cards().Count(c => c.Kind == LockWait.QueuedKind).ShouldBeGreaterThanOrEqualTo(1);

        // The refusal got its backoff: a look before the reset asks nothing, the look after it asks again.
        await checks.LookAsync(Ct);
        thrown().ShouldBe(asked);
        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        thrown().ShouldBeGreaterThan(asked);
    }

    [Fact]
    public async Task APersonsMergePressQueuedBehindTheLockThenRateLimitedLeavesTheReadyCardOpenWithNoDecisionRow()
    {
        await using var node = await NodeHarness.StartOnModelAsync(Ct);
        const string head = "cafe0000aaaabbbbccccdddd";
        const string url = "https://github.com/x/tianwen/pull/63";
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = node.Folder, Issue = 1, Branch = "flight/tia1", Worktree = Path.Combine(node.Folder, "plane-TIA1"),
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 63, PullRequestUrl = url,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow },
        });
        node.State.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
        node.GitHub.Pr = GhAnswers.PullRequestByBranch(number: 63, head: head, url: url);
        node.GitHub.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        var ready = node.State.RaiseCard(CardBin.Ring, LegCommander.PrReady, "flight/TIA1", "TIA1's PR #63 is ready to merge", "Planets: 1 leg done.",
            [new CardChoice { Label = "Merge", Verb = Verbs.Merge, Target = "flight/TIA1", Args = [head] }], link: url);
        var thrown = 0;
        node.GitHub.OnCall = call =>
        {
            if (call == nameof(IGitHub.MergeAsync))
            {
                thrown++;
                throw new RateLimitedException($"gh could not merge #63: {Limit}", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30));
            }
            return Task.CompletedTask;
        };
        var legs = node.App.Services.GetRequiredService<LegCommander>();
        legs.LockPatience = TimeSpan.Zero;
        await legs.Lock.WaitAsync(Verbs.Merge, "flight/other", Ct);

        var pressed = await node.App.Services.GetRequiredService<NodeCommands>().RunAsync(
            new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(ready.Id), Args = ["Merge"], Who = "gui" }, Ct);

        // The client is told at once that it is queued; nothing has run, and the card says an answer is underway.
        pressed.Ok.ShouldBeTrue(pressed.Error);
        thrown.ShouldBe(0);
        node.State.Cards().Single(c => c.Id == ready.Id).Answering.ShouldNotBeNull();

        legs.Lock.Release();
        await UntilAsync(() => node.State.Cards().Single(c => c.Id == ready.Id).Answering is null);

        thrown.ShouldBe(1);
        var card = node.State.Cards().Single(c => c.Id == ready.Id);
        card.State.ShouldBe(CardState.Open);
        node.State.Decisions().ShouldNotContain(d => d.Subject == "flight/TIA1" && d.Kind == DecisionKinds.Merge && d.Choice == "Merge");
        node.State.Decisions().ShouldNotContain(d => d.Subject == ready.Subject && d.Choice == "Merge");
    }
}
