using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The jobs half of a reboot made ready (#916): a running job is let finish within the bound and ends as usual; one past it is stopped through the
/// launcher's tree end and goes back to Queued in its old place with its owner told nothing and its first log kept; a check's waiter stays, so the
/// check's finish gets the result of the run after done; ready waits for the jobs, and the headline counts them. In memory: fake launcher, fake clock.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class RebootMoveTestsJobs : JobTestsBase
{
    public RebootMoveTestsJobs() : base(fakeLauncher: true)
    {
        // The fixture's own idle worker session is not a session of this request.
        _state.PutSession(_state.Sessions().Single() with { Archived = true });
    }

    private readonly RebootHold _hold = new();
    private string Folder => RebootPrep.FolderIn(Path.Combine(_root, "data"));

    private (JobRunner Jobs, Clock Clock, RebootPrep Prep) Rig()
    {
        var (jobs, clock, _, _) = Idle();
        jobs.MaxRunning = 2;
        jobs.SiblingsOf = _ => [];
        jobs.OneHeavyAtATime = false;
        jobs.Reboot = _hold;
        var prep = new RebootPrep(_state, clock, Folder, _hold)
        {
            Say = (_, _, _) => Task.FromResult(true),
            SetMaintenance = _ => { },
            RunningJobs = jobs.RunningHere,
            StopJobs = jobs.StopForReboot,
            Lifted = () => jobs.Dispatch(JobRunner.LookAgain.Instance),
        };
        return (jobs, clock, prep);
    }

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    [Fact]
    public async Task AJobThatEndsWithinTheBoundEndsAsUsualAndReadyWaitsForIt()
    {
        var (jobs, clock, prep) = Rig();
        var id = Hand(jobs, Sleep(30));
        await Until(id, j => j.State == JobState.Running);

        await prep.RequestAsync("seb", "kernel", Ct);
        clock.Advance(TimeSpan.FromMinutes(2));
        await prep.TickAsync(Ct);

        prep.Ready.ShouldBeFalse("a job still runs, inside the bound");
        prep.Status().ShouldContain($"{id} (job): running");
        Row(id).State.ShouldBe(JobState.Running);

        Fake.ShouldNotBeNull().Finish(id);
        await Until(id, j => j.EndedAt is not null);
        await prep.TickAsync(Ct);

        Row(id).State.ShouldBe(JobState.Succeeded);
        Row(id).StoppedForRebootAt.ShouldBeNull();
        prep.Ready.ShouldBeTrue();
        prep.Headline.ShouldBe("Ready to reboot: 0 sessions saved, 0 running");
    }

    [Fact]
    public async Task AJobPastTheBoundIsStoppedQueuedAgainWithItsLogKeptItsOwnerToldNothingAndRunsAfterDone()
    {
        var (jobs, clock, prep) = Rig();
        var id = Hand(jobs, Sleep(30));
        await Until(id, j => j.State == JobState.Running);
        var queuedAt = Row(id).QueuedAt;
        var log = Row(id).LogPath;
        File.WriteAllText(log, "first run's log\n");
        _said.Clear();

        await prep.RequestAsync("seb", "kernel", Ct);
        clock.Advance(prep.Bound + TimeSpan.FromSeconds(1));
        await prep.TickAsync(Ct);
        var queued = await Until(id, j => j.State == JobState.Queued);
        await prep.TickAsync(Ct);

        queued.StoppedForRebootAt.ShouldNotBeNull();
        (queued.EndedAt, queued.Error, queued.Pid).ShouldBe((null, null, null));
        queued.QueuedAt.ShouldBe(queuedAt, "back in its old place");
        queued.Told.ShouldBeFalse();
        _said.ShouldBeEmpty("its owner is not told it failed");
        File.ReadAllText($"{log}.before-reboot").ShouldContain("first run's log");
        jobs.RunningHere().ShouldBeEmpty();
        prep.Ready.ShouldBeTrue();
        prep.Headline.ShouldBe("Ready to reboot: 0 saved here, 1 job stopped and queued again, 0 running");
        prep.Status().ShouldContain($"{id} (job): stopped for the reboot, queued again");

        // The hold keeps it queued; after done it starts again by itself.
        jobs.Dispatch(new JobRunner.HandedOver(Row(id)));
        Row(id).State.ShouldBe(JobState.Queued);
        prep.Done("seb");
        await Until(id, j => j.State == JobState.Running);
        Fake.ShouldNotBeNull().Exit(id, 0);
        (await Until(id, j => j.EndedAt is not null)).State.ShouldBe(JobState.Succeeded);
    }

    [Fact]
    public async Task ACheckPastTheBoundIsQueuedAgainAndItsFinishGetsTheResultOfTheRunAfterDoneNotAFailure()
    {
        var (jobs, clock, prep) = Rig();
        var check = jobs.RunCheckAsync("TIA1", "parser", Sleep(60), _root, TimeSpan.FromMinutes(30), Ct);
        var id = _state.Jobs().Single(j => j.Kind == JobKind.Check).Id;
        jobs.Dispatch(new JobRunner.HandedOver(Row(id)));
        await Until(id, j => j.State == JobState.Running);

        await prep.RequestAsync("seb", "kernel", Ct);
        clock.Advance(prep.Bound + TimeSpan.FromSeconds(1));
        await prep.TickAsync(Ct);
        await Until(id, j => j.State == JobState.Queued);

        check.IsCompleted.ShouldBeFalse("the finish still waits: a stopped check is no failed one");
        Row(id).StoppedForRebootAt.ShouldNotBeNull();
        prep.Status().ShouldContain($"{id} (check of TIA1/parser): stopped for the reboot");

        jobs.Dispatch(new JobRunner.HandedOver(Row(id)));
        prep.Done("seb");
        await Until(id, j => j.State == JobState.Running);
        Fake.ShouldNotBeNull().Exit(id, 0);

        var run = await check.WaitAsync(WaitCeiling, Ct);
        run.Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task ABenchmarkGoesTheSameWayAndIsNamedInTheStatus()
    {
        var (jobs, clock, prep) = Rig();
        var (id, ended) = jobs.QueueBench(Sleep(60), _root, TimeSpan.FromMinutes(30), owner: null, local: true);
        jobs.Dispatch(new JobRunner.HandedOver(Row(id)));
        await Until(id, j => j.State == JobState.Running);

        await prep.RequestAsync("seb", "kernel", Ct);
        prep.Status().ShouldContain($"{id} (benchmark): running");
        clock.Advance(prep.Bound + TimeSpan.FromSeconds(1));
        await prep.TickAsync(Ct);
        await Until(id, j => j.State == JobState.Queued);

        ended.IsCompleted.ShouldBeFalse();
        prep.Status().ShouldContain($"{id} (benchmark): stopped for the reboot");
    }

    [Fact]
    public async Task AJobThatRunsOnAnotherNodeIsLeftAloneAndHoldsNothingUp()
    {
        var (jobs, clock, prep) = Rig();
        _state.PutJob(new JobRow
        {
            Id = "m1", Node = "DE1", RemoteId = "j9", Command = "dotnet test", Cwd = _root, State = JobState.Running, LogPath = Path.Combine(_root, "m1.log"),
            Timeout = TimeSpan.FromMinutes(30), StartedAt = clock.GetUtcNow(),
        });

        await prep.RequestAsync("seb", "kernel", Ct);
        clock.Advance(prep.Bound + TimeSpan.FromSeconds(1));
        await prep.TickAsync(Ct);

        jobs.RunningHere().ShouldBeEmpty();
        prep.Ready.ShouldBeTrue();
        Row("m1").State.ShouldBe(JobState.Running);
    }
}
