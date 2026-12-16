using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A running job that has held its slot past <see cref="JobRunner.LongJobWindow"/> while another waits rings once (pilot #895), with a
/// choice that cancels it. The clock is the test's; the runner is not started, so the test is its dispatcher.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class LongJobRingTests : JobTestsBase
{
    private CardRow[] LongCards(bool openOnly = true) => [.. _state.Cards(openOnly).Where(c => c.Kind == JobRunner.LongJobKind)];

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARunningJobPastTheWindowWithAJobQueuedBehindItRaisesOneRingCardWhoseChoiceCancelsIt()
    {
        var (jobs, clock, _, gone) = Idle();
        var first = Hand(jobs, Sleep(60));
        var second = Hand(jobs, Echo("later"));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldBeEmpty();

        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        var card = LongCards().ShouldHaveSingleItem();
        (card.Kind, card.Bin, card.Subject).ShouldBe((JobRunner.LongJobKind, CardBin.Ring, Verbs.JobTarget(first)));
        card.Title.ShouldContain(first);
        card.Title.ShouldContain("se1-tia1-parser");
        card.Title.ShouldContain("21m");
        (card.Detail ?? "").ShouldContain(Sleep(60));
        (card.Detail ?? "").ShouldContain(second);
        var choice = card.Choices.ShouldHaveSingleItem();
        (choice.Label, choice.Verb, choice.Target).ShouldBe(($"Cancel job {first}", Verbs.CancelJob, Verbs.JobTarget(first)));

        // The choice is a plain cancel-job of the job: it ends it.
        jobs.Cancel(new CommandRequest { Verb = choice.Verb, Target = choice.Target, Who = "controller" }).Ok.ShouldBeTrue();
        await Until(first, j => j.EndedAt is not null);
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        LongCards().ShouldBeEmpty();
        LongCards(openOnly: false).ShouldHaveSingleItem();
        await gone(second);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AJobPastTheWindowWithNothingQueuedBehindItRaisesNoCard()
    {
        var (jobs, clock, _, gone) = Idle();
        var first = Hand(jobs, Sleep(60));

        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        LongCards(openOnly: false).ShouldBeEmpty();
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ACardIsRaisedOncePerJobAndClosesWhenTheQueueEmpties()
    {
        var (jobs, clock, _, gone) = Idle();
        var first = Hand(jobs, Sleep(60));
        var second = Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldHaveSingleItem();

        // The waiting job leaves; nothing waits any more, so the card closes, and a new waiter does not raise it again.
        jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(second), Who = "controller" });
        jobs.Dispatch(new JobRunner.Withdrawn(second, "controller"));
        LongCards().ShouldBeEmpty();
        Hand(jobs, Echo("again"));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldBeEmpty();
        LongCards(openOnly: false).ShouldHaveSingleItem();

        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    // PIL1907: "a card was raised for this job" is read back from the stored cards when a node restarts. The first runner stands
    // for the node that stopped (not stopped here: its watch of a running job would never end); the second is the new node's, on the
    // same state, clock and in-memory launcher. A runner that is not started reads no channel, so the test hands over the carried
    // queued rows itself, as the dispatcher would.
    private async Task<JobRunner> Restarted(Clock clock, bool lookBeforeHandOver = false, bool handOver = true)
    {
        var second = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), clock)
        {
            Launcher = Fake.ShouldNotBeNull(), FreeMemory = () => null, IdleWindow = TimeSpan.FromMinutes(15), IdleCpu = TimeSpan.FromSeconds(5),
        };
        clock.Advanced = second.NudgeWatches;
        await second.RecoverAsync(Ct);
        if (lookBeforeHandOver)
        {
            second.Dispatch(JobRunner.LookAgain.Instance);
        }
        foreach (var queued in _state.LocalJobs().Where(j => handOver && j.State == JobState.Queued).OrderBy(j => j.QueuedAt ?? j.StartedAt).ThenBy(j => j.Id, StringComparer.Ordinal))
        {
            second.Dispatch(new JobRunner.HandedOver(queued));
        }
        return second;
    }

    [Fact]
    public async Task ARestartedNodeDoesNotRingAgainForAJobWhoseCardWasRaisedAndClosed()
    {
        UseFake();
        var (jobs, clock, _, _) = Idle();
        var first = Hand(jobs, Sleep(60));
        var waiter = Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldHaveSingleItem();
        jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(waiter), Who = "controller" });
        jobs.Dispatch(new JobRunner.Withdrawn(waiter, "controller"));
        LongCards().ShouldBeEmpty();
        Hand(jobs, Echo("again"));

        var second = await Restarted(clock);
        second.Dispatch(JobRunner.LookAgain.Instance);
        second.Dispatch(JobRunner.LookAgain.Instance);

        second.IsRunning(first).ShouldBeTrue();
        LongCards(openOnly: false).ShouldHaveSingleItem();
        LongCards().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestartedNodeKeepsAnOpenCardOpenAndRingsNoSecondOneWhileTheWaiterIsQueued(bool lookBeforeHandOver)
    {
        UseFake();
        var (jobs, clock, _, _) = Idle();
        var first = Hand(jobs, Sleep(60));
        Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        var card = LongCards().ShouldHaveSingleItem();

        // A look that reaches the dispatcher before the carried job's HandedOver finds _queue empty though a job waits.
        var second = await Restarted(clock, lookBeforeHandOver);
        clock.Advance(TimeSpan.FromMinutes(1));
        second.Dispatch(JobRunner.LookAgain.Instance);
        second.Dispatch(JobRunner.LookAgain.Instance);

        second.IsRunning(first).ShouldBeTrue();
        LongCards(openOnly: false).ShouldHaveSingleItem().Id.ShouldBe(card.Id);
        LongCards().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARestartedNodeClosesAnOpenCardWhenItsJobEnds()
    {
        UseFake();
        var (jobs, clock, _, _) = Idle();
        var first = Hand(jobs, Sleep(60));
        Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldHaveSingleItem();

        var second = await Restarted(clock);
        var freed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.SlotFreed += id => freed.TrySetResult();
        Fake.ShouldNotBeNull().Finish(first);
        await freed.Task.WaitAsync(WaitCeiling, Ct);
        second.Dispatch(JobRunner.LookAgain.Instance);

        LongCards().ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == JobRunner.LongJobKind).Outcome.ShouldNotBeNull().ShouldContain("the job ended");
    }

    [Fact]
    public async Task ARestartedNodeClosesAnOpenCardWhenItsJobEndsBeforeTheCarriedWaiterIsHandedOver()
    {
        UseFake();
        var (jobs, clock, _, _) = Idle();
        var first = Hand(jobs, Sleep(60));
        Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldHaveSingleItem();

        // No ring attempt comes first: _queue is empty, the waiter's row is Queued, and only the seeded set knows the card.
        var second = await Restarted(clock, handOver: false);
        var freed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.SlotFreed += id => freed.TrySetResult();
        Fake.ShouldNotBeNull().Finish(first);
        await freed.Task.WaitAsync(WaitCeiling, Ct);
        second.Dispatch(JobRunner.LookAgain.Instance);

        LongCards().ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == JobRunner.LongJobKind).Outcome.ShouldNotBeNull().ShouldContain("the job ended");
    }

    [Fact]
    public async Task ARestartedNodeClosesAnOpenCardWhoseWaiterEndedWhileNoNodeRanAtItsFirstLook()
    {
        UseFake();
        var (jobs, clock, _, _) = Idle();
        var first = Hand(jobs, Sleep(60));
        var waiter = Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldHaveSingleItem();

        // The waiter's row ends while no node runs, not through the first runner (which would close the card itself).
        var row = _state.LocalJobs().Single(j => j.Id == waiter);
        _state.PutJob(row with { State = JobState.Cancelled, Error = "cancelled by controller", EndedAt = clock.GetUtcNow() });
        var second = await Restarted(clock);
        second.Dispatch(JobRunner.LookAgain.Instance);

        second.IsRunning(first).ShouldBeTrue();
        LongCards().ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == JobRunner.LongJobKind).Outcome.ShouldNotBeNull().ShouldContain("nothing waits behind it now");
    }

    [Fact]
    public async Task ARestartedNodeClosesAnOpenCardOfAJobThatEndedWhileNoNodeRanAtItsFirstLook()
    {
        UseFake();
        var (jobs, clock, _, _) = Idle();
        var first = Hand(jobs, Sleep(60));
        Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldHaveSingleItem();

        // It ends and its row says so, while the first runner (the stopped node) no longer looks at cards.
        Fake.ShouldNotBeNull().Finish(first);
        await Until(first, j => j.EndedAt is not null);
        var second = await Restarted(clock);
        second.Dispatch(JobRunner.LookAgain.Instance);

        LongCards().ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == JobRunner.LongJobKind).Outcome.ShouldNotBeNull().ShouldContain("the job ended");
    }

    [Fact]
    public async Task ARestartedNodeClosesAnOpenCardWhenItsWaiterIsCancelled()
    {
        UseFake();
        var (jobs, clock, _, _) = Idle();
        var first = Hand(jobs, Sleep(60));
        var waiter = Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        LongCards().ShouldHaveSingleItem();

        var second = await Restarted(clock);
        second.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(waiter), Who = "controller" });
        second.Dispatch(new JobRunner.Withdrawn(waiter, "controller"));
        second.Dispatch(JobRunner.LookAgain.Instance);

        second.IsRunning(first).ShouldBeTrue();
        LongCards().ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == JobRunner.LongJobKind).Outcome.ShouldNotBeNull().ShouldContain("nothing waits behind it now");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AJobUnderTheWindowRaisesNoCard()
    {
        var (jobs, clock, _, gone) = Idle();
        var first = Hand(jobs, Sleep(60));
        Hand(jobs, Echo("later"));

        clock.Advance(TimeSpan.FromMinutes(19));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        LongCards(openOnly: false).ShouldBeEmpty();
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }
}
