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

    private async Task<CardRow?> RingWith(JobProgress? reading)
    {
        UseFake();
        var (jobs, clock, _, gone) = Idle();
        var first = Hand(jobs, "stack M42");
        Hand(jobs, "later");
        clock.Advance(TimeSpan.FromMinutes(21));
        if (reading is not null)
        {
            _state.PutJob(_state.Jobs().Single(j => j.Id == first) with { Progress = reading });
        }
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        var card = LongCards().SingleOrDefault();
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
        return card;
    }

    [Fact]
    public async Task AJobAwakeTenMinutesAndAsleepTwoHoursRaisesNoCard()
    {
        UseFake();
        var (jobs, clock, _, gone) = Idle();
        var sleep = new SleepClock(_state, clock);
        jobs.Sleep = sleep;
        var first = Hand(jobs, "stack M42");
        var second = Hand(jobs, "later");
        sleep.Observe();
        StayAwake(clock, sleep, TimeSpan.FromMinutes(10));
        // The machine sleeps two hours, and the test does not look at the sleep clock after it: the dispatch has to have the span counted (#1889).
        clock.Advance(TimeSpan.FromHours(2));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        _state.Jobs().Single(j => j.Id == first).SleptFor.ShouldBeInRange(TimeSpan.FromHours(1.9), TimeSpan.FromHours(2), "the ten minutes before the sleep count as awake");
        _state.Jobs().Single(j => j.Id == second).State.ShouldBe(JobState.Queued);
        LongCards(openOnly: false).ShouldBeEmpty("a job awake ten minutes has not held its slot past the window");
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ASleepBetweenTheDispatchsSleepLookAndItsLongJobCheckRaisesNoCard()
    {
        UseFake();
        var (jobs, clock, _, gone) = Idle();
        var sleep = new SleepClock(_state, clock);
        jobs.Sleep = sleep;
        // The watch of the first job sits down on a delay of four hours and is not woken, so only the dispatch looks at the sleep clock.
        var fourHours = TimeSpan.FromHours(4);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs.FollowEvery = fourHours;
        clock.Advanced = null;
        clock.VirtualTimers = true;
        clock.TimerMade = due =>
        {
            if (due == fourHours)
            {
                parked.TrySetResult();
            }
        };
        var first = HandTimed(jobs, "stack M42", (int)JobRunner.MaxTimeout.TotalSeconds);
        await parked.Task.WaitAsync(WaitCeiling, Ct);
        var second = Hand(jobs, "later");
        sleep.Observe();
        sleep.Error = new JumpOnFirstLine(() => clock.Advance(TimeSpan.FromHours(2)));

        // The dispatch's look records this one, and the machine sleeps two hours more before the long-job check (#2158).
        clock.Advance(TimeSpan.FromMinutes(10));
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        _state.Jobs().Single(j => j.Id == second).State.ShouldBe(JobState.Queued);
        LongCards(openOnly: false).ShouldBeEmpty($"a job awake seconds has not held its slot past the window, slept {_state.Jobs().Single(j => j.Id == first).SleptFor}");
        await gone(first);
        await jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheRingStatesTheReadingAndTheTimeLeftAtItsRate()
    {
        var card = await RingWith(new JobProgress { Done = 100, Total = 400, Unit = "frames", MovedAt = DateTimeOffset.UnixEpoch });

        // 21 minutes for a quarter: 63 minutes to go.
        (card.ShouldNotBeNull().Detail ?? "").ShouldContain("100/400 frames");
        (card.Detail ?? "").ShouldContain("about 63 min left at its rate");
    }

    [Fact]
    public async Task TheRingStatesNoTimeLeftWithoutATotalOrWithNothingDone()
    {
        var noTotal = await RingWith(new JobProgress { Done = 100, Unit = "frames" });
        (noTotal.ShouldNotBeNull().Detail ?? "").ShouldContain("100 frames");
        (noTotal.Detail ?? "").ShouldNotContain("min left");
    }

    [Fact]
    public async Task TheRingIsUnchangedForAJobWithNoReading()
    {
        var card = await RingWith(null);

        (card.ShouldNotBeNull().Detail ?? "").ShouldNotContain("It reads");
        (card.Detail ?? "").ShouldNotContain("min left");
    }

    [Fact]
    public void TheTimeLeftIsKnownOnlyWithATotalAndDoneAboveZeroWithinIt()
    {
        var now = DateTimeOffset.UnixEpoch.AddHours(2);
        var row = new JobRow { Id = "j1", Command = "c", Cwd = "d", State = JobState.Running, LogPath = "l", Timeout = TimeSpan.FromHours(3), StartedAt = DateTimeOffset.UnixEpoch.AddHours(1) };
        (row with { Progress = new JobProgress { Done = 1, Total = 4 } }).TimeLeft(now).ShouldBe(TimeSpan.FromMinutes(180));
        (row with { PausedFor = TimeSpan.FromMinutes(30), Progress = new JobProgress { Done = 1, Total = 4 } }).TimeLeft(now).ShouldBe(TimeSpan.FromMinutes(90));
        // #1889: a 2 h sleep is not run time, so 10 awake minutes at 25% leave 30 minutes, not 150.
        (row with { StartedAt = now.AddMinutes(-130), SleptFor = TimeSpan.FromHours(2), Progress = new JobProgress { Done = 1, Total = 4 } }).TimeLeft(now).ShouldBe(TimeSpan.FromMinutes(30));
        (row with { Progress = new JobProgress { Done = 0, Total = 4 } }).TimeLeft(now).ShouldBeNull();
        (row with { Progress = new JobProgress { Done = 5, Total = 4 } }).TimeLeft(now).ShouldBeNull();
        (row with { Progress = new JobProgress { Done = 1 } }).TimeLeft(now).ShouldBeNull();
        row.TimeLeft(now).ShouldBeNull();
    }

    [Fact]
    public async Task ABenchWaitingOnAnOrdinaryJobAndAKeptJobRaisesNoCardForTheOrdinaryJob()
    {
        UseFake();
        var (jobs, clock, _, gone) = Idle();
        jobs.MaxRunning = 4;
        var first = Hand(jobs, Sleep(60));
        var kept = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [Verbs.KeepArg, _root, "0", Sleep(61)], Who = "owner" }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == kept)));
        var bench = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/a1b2c3d4", Args = [Verbs.AloneArg, _root, "0", Echo("bench")], Who = "se1-tia1-parser" }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == bench)));

        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        _state.Jobs().Single(j => j.Id == bench).State.ShouldBe(JobState.Queued);
        LongCards(openOnly: false).ShouldBeEmpty();
        await gone(first);
        await gone(kept);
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
        clock.Advance(TimeSpan.FromMinutes(21));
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
        clock.Advance(TimeSpan.FromMinutes(21));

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
        _state.Cards().Single(c => c.Kind == JobRunner.LongJobKind).Outcome.ShouldNotBeNull().ShouldContain("no queued job has waited past the long-job window now");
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
        _state.Cards().Single(c => c.Kind == JobRunner.LongJobKind).Outcome.ShouldNotBeNull().ShouldContain("no queued job has waited past the long-job window now");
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

    // PIL1919: the ring needs a queued job that has itself waited past the window and that the running job holds.
    private (JobRunner Jobs, Clock Clock) Held(int maxRunning = 1, Func<long?>? freeMemory = null)
    {
        UseFake();
        var (jobs, clock, _, _) = Idle(freeMemory: freeMemory);
        jobs.MaxRunning = maxRunning;
        jobs.SiblingsOf = _ => [];
        return (jobs, clock);
    }

    private string Repo(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        return path;
    }

    private string HandIn(JobRunner jobs, string cwd, string command, bool gui = false, bool alone = false)
    {
        var id = jobs.Run(new CommandRequest
        {
            Verb = Verbs.Run, Target = "session/a1b2c3d4", Who = "se1-tia1-parser",
            Args = [.. gui ? new[] { Verbs.GuiArg } : [], .. alone ? new[] { Verbs.AloneArg } : [], cwd, "0", command],
        }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == id)));
        return id;
    }

    private static void Look(JobRunner jobs) => jobs.Dispatch(JobRunner.LookAgain.Instance);

    [Fact]
    public void AJobFiftyThreeMinutesOldWithASecondQueuedNowRaisesNoCardNorAfterTheSecondStarts()
    {
        var (jobs, clock) = Held();
        var first = Hand(jobs, Sleep(60));
        clock.Advance(TimeSpan.FromMinutes(53));
        var second = Hand(jobs, Echo("later"));
        Look(jobs);
        LongCards(openOnly: false).ShouldBeEmpty();

        jobs.MaxRunning = 2;
        Look(jobs);
        _state.Jobs().Single(j => j.Id == second).State.ShouldNotBe(JobState.Queued);
        Look(jobs);

        jobs.IsRunning(first).ShouldBeTrue();
        LongCards(openOnly: false).ShouldBeEmpty();
    }

    [Fact]
    public void AWaiterPastTheWindowGetsOneCardNamingItAndItsWait()
    {
        var (jobs, clock) = Held();
        var first = Hand(jobs, Sleep(60));
        clock.Advance(TimeSpan.FromMinutes(32));
        var second = Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);
        Look(jobs);

        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        card.Title.ShouldContain("53m");
        card.Title.ShouldContain("21m");
        (card.Detail ?? "").ShouldContain(second);
        (card.Detail ?? "").ShouldContain("21m");
    }

    [Fact]
    public void AShortWaiterThatComesAndGoesDoesNotUseUpTheRingAndTheLaterOneIsTheOnlyOneNamed()
    {
        var (jobs, clock) = Held();
        var first = Hand(jobs, Sleep(60));
        clock.Advance(TimeSpan.FromMinutes(30));
        var short1 = Hand(jobs, Echo("short"));
        Look(jobs);
        jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(short1), Who = "controller" });
        jobs.Dispatch(new JobRunner.Withdrawn(short1, "controller"));
        LongCards(openOnly: false).ShouldBeEmpty();

        var later = Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);

        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        (card.Detail ?? "").ShouldContain(later);
        (card.Detail ?? "").ShouldNotContain(short1);
    }

    [Fact]
    public void WithTwoWaitersOnlyTheOnePastTheWindowIsNamedAndCounted()
    {
        var (jobs, clock) = Held();
        Hand(jobs, Sleep(60));
        var old = Hand(jobs, Echo("old"));
        clock.Advance(TimeSpan.FromMinutes(21));
        var fresh = Hand(jobs, Echo("fresh"));
        Look(jobs);

        var card = LongCards().ShouldHaveSingleItem();
        (card.Detail ?? "").ShouldContain(old);
        (card.Detail ?? "").ShouldNotContain(fresh);
        card.Title.ShouldContain("a job behind it waited");
        (card.Detail ?? "").ShouldContain("1 waiting past the window");
    }

    [Fact]
    public void WithTwoWaitersPastTheWindowTheTitleCountsThemAndNamesTheLongestWait()
    {
        var (jobs, clock) = Held();
        Hand(jobs, Sleep(60));
        var one = Hand(jobs, Echo("one"));
        clock.Advance(TimeSpan.FromMinutes(5));
        var two = Hand(jobs, Echo("two"));
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);

        var card = LongCards().ShouldHaveSingleItem();
        card.Title.ShouldContain("2 jobs");
        card.Title.ShouldContain("26m");
        (card.Detail ?? "").ShouldContain(one);
        (card.Detail ?? "").ShouldContain(two);
    }

    [Fact]
    public void AWaiterPastTheWindowThatTheRunningJobDoesNotHoldRaisesNoCardForIt()
    {
        var (jobs, clock) = Held(maxRunning: 3);
        var pilot = Repo("pilot");
        var lan = Repo("LAN.Lib");
        var runner = HandIn(jobs, lan, Sleep(60));
        clock.Advance(TimeSpan.FromMinutes(32));
        var holder = HandIn(jobs, pilot, Sleep(60));
        // Waits for the pilot job under jobs-per-repo, not for the LAN.Lib job.
        HandIn(jobs, pilot, Echo("same repo"));
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);

        LongCards(openOnly: false).Select(c => c.Subject).ShouldBe([Verbs.JobTarget(holder)]);
        LongCards(openOnly: false).ShouldNotContain(c => c.Subject == Verbs.JobTarget(runner));
    }

    [Fact]
    public void AGuiJobWaitingForAnotherGuiJobDoesNotRingTheOrdinaryJobRunningBeside()
    {
        var (jobs, clock) = Held(maxRunning: 3);
        jobs.GuiSlots = 1;
        jobs.DesktopProbe = () => null;
        var ordinary = HandIn(jobs, Repo("LAN.Lib"), Sleep(60));
        clock.Advance(TimeSpan.FromMinutes(32));
        var gui = HandIn(jobs, Repo("tianwen"), Sleep(60), gui: true);
        HandIn(jobs, Repo("pilot"), Echo("window"), gui: true);
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);

        LongCards(openOnly: false).Select(c => c.Subject).ShouldBe([Verbs.JobTarget(gui)]);
        LongCards(openOnly: false).ShouldNotContain(c => c.Subject == Verbs.JobTarget(ordinary));
    }

    [Fact]
    public void AWaiterOfAFlightOnHoldRaisesNoCard()
    {
        var (jobs, clock) = Held();
        var first = Hand(jobs, Sleep(60));
        _state.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/TIA1", Base = "main",
            State = FlightState.Flying, CreatedAt = clock.GetUtcNow(),
            OnHold = new FlightOnHold { By = "the owner", Reason = "wait", Since = clock.GetUtcNow() },
        });
        var held = Hand(jobs, Echo("held flight"));
        clock.Advance(TimeSpan.FromMinutes(53));
        Look(jobs);

        _state.Jobs().Single(j => j.Id == held).Step.ShouldNotBeNull().ShouldContain("hold");
        jobs.IsRunning(first).ShouldBeTrue();
        LongCards(openOnly: false).ShouldBeEmpty();
    }

    [Fact]
    public void AWaiterWithMaxJobsZeroRaisesNoCard()
    {
        var (jobs, clock) = Held();
        var first = Hand(jobs, Sleep(60));
        var held = Hand(jobs, Echo("held flight"));
        clock.Advance(TimeSpan.FromMinutes(53));
        jobs.MaxRunning = 0;
        Look(jobs);

        _state.Jobs().Single(j => j.Id == held).Step.ShouldNotBeNull();
        jobs.IsRunning(first).ShouldBeTrue();
        _state.Jobs().Single(j => j.Id == held).State.ShouldBe(JobState.Queued);
        LongCards(openOnly: false).ShouldBeEmpty();
    }

    [Fact]
    public void AWaiterHeldByMemoryRingsTheRunningJob()
    {
        var (jobs, clock) = Held(maxRunning: 2, freeMemory: () => 1);
        var first = Hand(jobs, Sleep(60));
        clock.Advance(TimeSpan.FromMinutes(32));
        var waiter = Hand(jobs, Echo("big"));
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);

        _state.Jobs().Single(j => j.Id == waiter).Step.ShouldNotBeNull().ShouldContain("free memory");
        LongCards().ShouldHaveSingleItem().Subject.ShouldBe(Verbs.JobTarget(first));
    }

    [Fact]
    public void ABenchmarkWaitingToRunAloneRingsTheRunningJob()
    {
        var (jobs, clock) = Held();
        var first = Hand(jobs, Sleep(60));
        clock.Advance(TimeSpan.FromMinutes(32));
        var bench = HandIn(jobs, _root, Echo("bench"), alone: true);
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);

        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        (card.Detail ?? "").ShouldContain(bench);
    }

    // PIL2120: under max-jobs auto a wait for cores makes a running job a holder only when the cores would be there without it.
    // 16 cores less the 2 of margin; outside load is a percent of the machine, so 78.75 is 12.6 cores and 31.25 is 5.
    private const long Gb = 1L << 30;
    private double _outside;
    private readonly Dictionary<string, double> _booked = [];
    private int _history;

    private (JobRunner Jobs, Clock Clock) AutoHeld(Func<long?>? freeMemory = null, bool hook = true)
    {
        UseFake();
        var (jobs, clock, _, _) = Idle(outsideCpu: hook ? () => _outside : null, freeMemory: freeMemory ?? (() => 40 * Gb));
        jobs.MaxRunning = 4;
        jobs.JobsPerRepo = 4;
        jobs.SiblingsOf = _ => [];
        jobs.AutoJobs = true;
        jobs.LoadRead = id => _booked.TryGetValue(id, out var cores) ? new JobRunner.JobLoad(cores, 0, cores) : null;
        _state.PutMachine(new MachineRow { SampledAt = DateTimeOffset.UtcNow, CpuPercent = 10, Cores = 16, MemoryUsed = 4 * Gb, MemoryTotal = 32 * Gb });
        return (jobs, clock);
    }

    /// <summary>Hands over a light command whose past runs averaged <paramref name="cores"/>; once it runs it is booked at those.</summary>
    private string HandSized(JobRunner jobs, string command, double cores)
    {
        var past = $"h{++_history}";
        _state.PutJob(new JobRow
        {
            Id = past, Command = command, Cwd = _root, State = JobState.Succeeded, ExitCode = 0, LogPath = Path.Combine(_root, past + ".log"),
            Timeout = JobRunner.DefaultTimeout, StartedAt = DateTimeOffset.UtcNow.AddHours(-2), EndedAt = DateTimeOffset.UtcNow.AddHours(-1), Told = true,
            MemoryKey = JobKey.Of(command, _root).ToString(), MemoryMedian = Gb, MemoryPeak = Gb, CoresAverage = cores, CoresPeak = cores,
        });
        var id = Hand(jobs, command);
        _booked[id] = cores;
        return id;
    }

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    private void PastTheWindow(JobRunner jobs, Clock clock)
    {
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);
        Look(jobs);
    }

    [Fact]
    public void AWaitThatOnlyLoadOutsidePilotCausesRingsNoRunningJob()
    {
        var (jobs, clock) = AutoHeld();
        _outside = 78.75;
        var first = HandSized(jobs, "tool-a run", 1);
        var waiter = HandSized(jobs, "tool-b run", 5.2);
        PastTheWindow(jobs, clock);

        jobs.IsRunning(first).ShouldBeTrue();
        Row(waiter).Step.ShouldNotBeNull().ShouldContain("outside pilot");
        LongCards(openOnly: false).ShouldBeEmpty();
    }

    [Fact]
    public void AJobRingsOnceItsOwnCoresHoldTheWaiterAfterTheLoadOutsidePilotFalls()
    {
        var (jobs, clock) = AutoHeld();
        _outside = 78.75;
        var first = HandSized(jobs, "tool-a run", 9);
        HandSized(jobs, "tool-b run", 5.2);
        PastTheWindow(jobs, clock);
        LongCards(openOnly: false).ShouldBeEmpty();

        // 14 - 9 = 5 cores free, still short of 5.2, and now it is the running job's booking that is short.
        _outside = 0;
        Look(jobs);
        Look(jobs);

        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        (card.Detail ?? "").ShouldNotContain("outside pilot");
    }

    [Fact]
    public void AWaiterShortOfCoresOnlyBecauseOfTheRunningJobRingsIt()
    {
        var (jobs, clock) = AutoHeld();
        var first = HandSized(jobs, "tool-a run", 10);
        HandSized(jobs, "tool-b run", 5.2);
        PastTheWindow(jobs, clock);

        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        (card.Detail ?? "").ShouldNotContain("outside pilot");
    }

    [Fact]
    public void TheCardNamesTheLoadOutsidePilotWhenItIsPartOfTheWait()
    {
        var (jobs, clock) = AutoHeld();
        _outside = 31.25;
        var first = HandSized(jobs, "tool-a run", 6);
        HandSized(jobs, "tool-b run", 5.2);
        PastTheWindow(jobs, clock);

        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        (card.Detail ?? "").ShouldContain("Work outside pilot uses ~5 cores and is part of that wait.");
    }

    [Fact]
    public void TheCardAndTheStepNameOnlyTheLoadThatDoesNotGiveWay()
    {
        var (jobs, clock) = AutoHeld(hook: false);
        jobs.Priority = JobPriority.Normal;
        // 5 cores of load at normal and 3.2 at idle.
        _state.PutMachine(new MachineRow
        {
            SampledAt = DateTimeOffset.UtcNow, CpuPercent = 51.25, OwnedCpuPercent = 0, OutsideIdleCpuPercent = 20, OutsideBelowNormalCpuPercent = 0,
            Cores = 16, MemoryUsed = 4 * Gb, MemoryTotal = 32 * Gb,
        });
        var first = HandSized(jobs, "tool-a run", 6);
        var waiter = HandSized(jobs, "tool-b run", 5.2);
        PastTheWindow(jobs, clock);

        Row(waiter).Step.ShouldNotBeNull().ShouldContain("work outside pilot uses ~5 cores");
        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        (card.Detail ?? "").ShouldContain("Work outside pilot uses ~5 cores and is part of that wait.");
    }

    [Fact]
    public void TheCardOfAJobBehindTheHeadNamesTheLoadOutsidePilotOfTheHeadsWait()
    {
        var (jobs, clock) = AutoHeld();
        _outside = 31.25;
        var first = HandSized(jobs, "tool-a run", 6);
        HandSized(jobs, "tool-b run", 5.2);
        clock.Advance(TimeSpan.FromMinutes(5));
        var later = HandSized(jobs, "tool-c run", 0.2);
        PastTheWindow(jobs, clock);

        Row(later).State.ShouldBe(JobState.Queued);
        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        (card.Detail ?? "").ShouldContain(later);
        (card.Detail ?? "").ShouldContain("Work outside pilot uses ~5 cores");
    }

    [Fact]
    public void OfTwoRunningJobsOnlyTheOneWhoseCoresWouldLetTheWaiterInRings()
    {
        var (jobs, clock) = AutoHeld();
        var quiet = HandSized(jobs, "tool-a run", 1);
        var big = HandSized(jobs, "tool-b run", 12);
        HandSized(jobs, "tool-c run", 5.2);
        PastTheWindow(jobs, clock);

        jobs.IsRunning(quiet).ShouldBeTrue();
        jobs.IsRunning(big).ShouldBeTrue();
        LongCards(openOnly: false).Select(c => c.Subject).ShouldBe([Verbs.JobTarget(big)]);
    }

    [Fact]
    public void AWaiterBehindAHeadThatOnlyLoadOutsidePilotHoldsRingsNoRunningJob()
    {
        var (jobs, clock) = AutoHeld();
        _outside = 78.75;
        var first = HandSized(jobs, "tool-a run", 1);
        var head = HandSized(jobs, "tool-b run", 5.2);
        var later = HandSized(jobs, "tool-c run", 0.2);
        PastTheWindow(jobs, clock);

        jobs.IsRunning(first).ShouldBeTrue();
        Row(head).State.ShouldBe(JobState.Queued);
        Row(later).State.ShouldBe(JobState.Queued);
        LongCards(openOnly: false).ShouldBeEmpty();
    }

    [Fact]
    public void AWaiterShortOfMemoryUnderAutoRingsTheRunningJobWhateverTheLoadOutsidePilot()
    {
        var (jobs, clock) = AutoHeld(freeMemory: () => 1);
        _outside = 78.75;
        var first = HandSized(jobs, "tool-a run", 1);
        var waiter = HandSized(jobs, "tool-b run", 5.2);
        PastTheWindow(jobs, clock);

        Row(waiter).Step.ShouldNotBeNull().ShouldContain("GB free");
        LongCards().ShouldHaveSingleItem().Subject.ShouldBe(Verbs.JobTarget(first));
    }

    // Clones by the marker in the command: A is the running job's and the head's, B the head's and the later job's.
    private static string[] ClonesByMarker(JobRow job)
    {
        var set = new List<string>();
        if (job.Command.Contains("cloneA"))
        {
            set.Add(Path.Combine(Path.GetTempPath(), "org-fake", "cloneA"));
        }
        if (job.Command.Contains("cloneB"))
        {
            set.Add(Path.Combine(Path.GetTempPath(), "org-fake", "cloneB"));
        }
        return [.. set];
    }

    [Fact]
    public void AWaiterBehindAHeadThatTheRunningJobHoldsRingsTheRunningJobAndNamesOnlyTheLaterWaiter()
    {
        var (jobs, clock) = Held(maxRunning: 3);
        jobs.SiblingsOf = ClonesByMarker;
        var first = HandIn(jobs, _root, Sleep(60) + " # cloneA");
        clock.Advance(TimeSpan.FromMinutes(32));
        var head = HandIn(jobs, _root, Echo("head") + " # cloneA cloneB");
        var later = HandIn(jobs, _root, Echo("later") + " # cloneB");
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);

        // The head waits for the running job's clone; the later job has no reason of its own and waits behind the head.
        _state.Jobs().Single(j => j.Id == head).State.ShouldBe(JobState.Queued);
        _state.Jobs().Single(j => j.Id == later).State.ShouldBe(JobState.Queued);
        var card = LongCards().ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.JobTarget(first));
        (card.Detail ?? "").ShouldContain(later);
    }

    [Fact]
    public void AWaiterBehindAHeadThatSomethingElseHoldsDoesNotRingTheRunningJobNorUseUpItsRing()
    {
        var (jobs, clock) = Held(maxRunning: 3);
        jobs.SiblingsOf = ClonesByMarker;
        var first = HandIn(jobs, _root, Sleep(60) + " # cloneA");
        _state.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/TIA1", Base = "main",
            State = FlightState.Flying, CreatedAt = clock.GetUtcNow(),
            OnHold = new FlightOnHold { By = "the owner", Reason = "wait", Since = clock.GetUtcNow() },
        });
        clock.Advance(TimeSpan.FromMinutes(32));
        // The head's flight is on hold: no running job holds it, and the later job waits behind it.
        var head = Hand(jobs, Echo("head") + " # cloneB");
        var later = HandIn(jobs, _root, Echo("later") + " # cloneB");
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);

        _state.Jobs().Single(j => j.Id == head).Step.ShouldNotBeNull();
        _state.Jobs().Single(j => j.Id == later).State.ShouldBe(JobState.Queued);
        LongCards(openOnly: false).ShouldBeEmpty();
        jobs.IsRunning(first).ShouldBeTrue();
    }

    [Fact]
    public void ACardClosesWhenNoQueuedRowHasWaitedPastTheWindowEvenWithAShortWaiterStillQueued()
    {
        var (jobs, clock) = Held();
        Hand(jobs, Sleep(60));
        var waiter = Hand(jobs, Echo("later"));
        clock.Advance(TimeSpan.FromMinutes(21));
        Look(jobs);
        LongCards().ShouldHaveSingleItem();

        jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(waiter), Who = "controller" });
        jobs.Dispatch(new JobRunner.Withdrawn(waiter, "controller"));
        var fresh = Hand(jobs, Echo("fresh"));
        Look(jobs);

        _state.Jobs().Single(j => j.Id == fresh).State.ShouldBe(JobState.Queued);
        LongCards().ShouldBeEmpty();
        var outcome = _state.Cards().Single(c => c.Kind == JobRunner.LongJobKind).Outcome.ShouldNotBeNull();
        outcome.ShouldContain("no queued job has waited past the long-job window now");
        outcome.ShouldNotContain("nothing waits");
    }
}
