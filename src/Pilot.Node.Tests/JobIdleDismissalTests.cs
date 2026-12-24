using System.Collections.Concurrent;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1920 (PIL1920): a job-idle card a person or the watchtower dismissed stays dismissed for its job. The title carries the idle
/// time, so the dismissal is found by the job (the card's cause), not by the title. Everything runs on the fake clock, the fake CPU
/// table and the fake launcher: no real process and no wall-clock wait.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobIdleDismissalTests : JobTestsBase
{
    private const string Reason = "dismissed: it compresses a 21 GB file on a busy disk";

    public JobIdleDismissalTests() : base(fakeLauncher: true)
    {
    }

    // The first job idle past its window with a second behind it: one open card.
    private CardRow RaiseFirstCard(JobRunner jobs, Clock clock, ConcurrentDictionary<string, TimeSpan> cpu, string first)
    {
        cpu[first] = TimeSpan.FromSeconds(1);
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        clock.Advance(TimeSpan.FromMinutes(16));
        cpu[first] = TimeSpan.FromSeconds(2);
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        return IdleCards().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ADismissedIdleCardIsNotRaisedAgainAtTheNextLookAndRepeatDetectorFindsNoPair()
    {
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, Sleep(60));
        Hand(jobs, Echo("later"));
        var card = RaiseFirstCard(jobs, clock, cpu, first);

        _state.CloseCard(card.Id, Reason, "watchtower").ShouldBeTrue();
        clock.Advance(TimeSpan.FromMinutes(1));
        cpu[first] = TimeSpan.FromSeconds(3);
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        IdleCards().ShouldBeEmpty();
        IdleCards(openOnly: false).ShouldHaveSingleItem();
        new RepeatDetector(_state, new FailureLedger(), TimeProvider.System).Look().ShouldBeEmpty();

        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ARestartedRunnerRaisesNoCardForADismissedJobUntilTheDismissalHoldHasPassed()
    {
        var (previous, clock, cpu, gone) = Idle();
        previous.MaxRunning = 1;
        previous.SiblingsOf = _ => [];
        var first = Hand(previous, Sleep(60));
        await Until(first, j => j.State == JobState.Running);
        Hand(previous, Echo("later"));
        var card = RaiseFirstCard(previous, clock, cpu, first);
        _state.CloseCard(card.Id, Reason, "watchtower").ShouldBeTrue();

        // The restarted node: a runner over the same state and the same fake processes, with an idle window of its own.
        using var next = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), clock)
        {
            Launcher = Fake.ShouldNotBeNull(),
            FreeMemory = () => null,
            IdleWindow = TimeSpan.FromMinutes(15),
            IdleCpu = TimeSpan.FromSeconds(5),
            JobCpu = id => cpu.TryGetValue(id, out var used) ? used : null,
            MaxRunning = 1,
            SiblingsOf = _ => [],
        };
        await next.RecoverAsync(Ct);
        Hand(next, Echo("waiting"));

        next.Dispatch(JobRunner.LookAgain.Instance);
        // 17 minutes, not the 16 of the first card: the title differs, so only the job's own key can find the dismissal.
        clock.Advance(TimeSpan.FromMinutes(17));
        next.Dispatch(JobRunner.LookAgain.Instance);
        IdleCards().ShouldBeEmpty();

        // Positive control: past the hold the same look raises a card, so the test cannot pass on an empty queue.
        // The state runs on the real clock, so a zero hold is one that has already passed.
        _state.DismissalHolds = TimeSpan.Zero;
        clock.Advance(TimeSpan.FromMinutes(1));
        next.Dispatch(JobRunner.LookAgain.Instance);
        // The card is about the dismissed job itself, not about the job waiting behind it.
        IdleCards().ShouldHaveSingleItem().Subject.ShouldBe($"job/{first}");

        await gone(first);
        await previous.StopAsync(CancellationToken.None);
        await next.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ACardTheNodeClosedBecauseTheQueueEmptiedDoesNotComeAgainInTheSameStretch()
    {
        var (jobs, clock, cpu, gone) = Idle();
        var first = Hand(jobs, Sleep(60));
        var second = Hand(jobs, Echo("later"));
        RaiseFirstCard(jobs, clock, cpu, first);

        jobs.Dispatch(new JobRunner.Withdrawn(second, "controller"));
        IdleCards().ShouldBeEmpty();
        IdleCards(openOnly: false).ShouldHaveSingleItem().Outcome.ShouldNotBeNull().ShouldNotContain("dismissed");

        Hand(jobs, Echo("another"));
        clock.Advance(TimeSpan.FromMinutes(1));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        IdleCards().ShouldBeEmpty();
        IdleCards(openOnly: false).ShouldHaveSingleItem();

        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AnotherIdleJobGetsItsOwnCardWhileTheDismissedOneStaysQuiet()
    {
        var (jobs, clock, cpu, gone) = Idle();
        jobs.MaxRunning = 2;
        var first = Hand(jobs, Sleep(60));
        var other = Hand(jobs, Sleep(61));
        Hand(jobs, Echo("later"));
        cpu[first] = TimeSpan.FromSeconds(1);
        cpu[other] = TimeSpan.FromSeconds(1);
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        clock.Advance(TimeSpan.FromMinutes(16));
        cpu[first] = TimeSpan.FromSeconds(2);
        cpu[other] = TimeSpan.FromSeconds(2);
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        var card = IdleCards().Single(c => c.Subject == Verbs.JobTarget(first));
        IdleCards().Select(c => c.Subject).ShouldContain(Verbs.JobTarget(other));
        _state.CloseCard(card.Id, Reason, "watchtower").ShouldBeTrue();

        clock.Advance(TimeSpan.FromMinutes(1));
        cpu[first] = TimeSpan.FromSeconds(3);
        cpu[other] = TimeSpan.FromSeconds(3);
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        IdleCards().Select(c => c.Subject).ShouldBe([Verbs.JobTarget(other)]);

        await gone(first);
        await gone(other);
        await jobs.StopAsync(CancellationToken.None);
    }
}
