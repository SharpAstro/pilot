using System.Collections.Concurrent;
using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A kept job (<c>pilot run --keep</c>, PIL653) holds all night: up to 72 h, no max-jobs slot, jobs-per-repo share or heavy place, never
/// cancelled with its owner or a landing, never rung for. Each rule on the in-memory launcher, a hand-moved clock and a fake process
/// table: no real process, nothing waited on.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class KeptJobTests : JobTestsBase
{
    private const string Heavy = "dotnet test Foo.Tests -c Release --filter Name";

    public KeptJobTests() : base(fakeLauncher: true)
    {
    }

    private CommandResult RunWith(JobRunner jobs, string[] flags, string command, long seconds = 0, string target = Verbs.NodeTarget) =>
        jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = target, Args = [.. flags, _root, seconds.ToString(CultureInfo.InvariantCulture), command], Who = "owner" });

    private string Hand(JobRunner jobs, string[] flags, string command, long seconds = 0, string target = Verbs.NodeTarget)
    {
        var id = RunWith(jobs, flags, command, seconds, target).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == id)));
        return id;
    }

    private string HandKept(JobRunner jobs, string command, long seconds = 0, string target = Verbs.NodeTarget) => Hand(jobs, [Verbs.KeepArg], command, seconds, target);

    private string HandPlain(JobRunner jobs, string command) => Hand(jobs, [], command);

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    private (JobRunner Jobs, Clock Clock, ConcurrentDictionary<string, TimeSpan> Cpu) Quiet()
    {
        var (jobs, clock, cpu, _) = Idle(freeMemory: () => _free);
        jobs.SiblingsOf = _ => [];
        jobs.MaxRunning = 1;
        jobs.JobsPerRepo = 1;
        jobs.OneHeavyAtATime = true;
        return (jobs, clock, cpu);
    }

    private void PutAdHoc(string id) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "my-session", Kind = SessionKind.Background, Cwd = _root,
        Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    });

    [Fact]
    public void RunKeepMakesAKeptRowWhoseTimeoutDefaultsTo24HoursAndMayBe72()
    {
        var (jobs, _, _) = Quiet();

        Row(HandKept(jobs, Sleep(60))).Kept.ShouldNotBeNull();
        Row(HandKept(jobs, Sleep(61))).Timeout.ShouldBe(TimeSpan.FromHours(24));
        Row(HandKept(jobs, Sleep(62), (long)TimeSpan.FromHours(72).TotalSeconds)).Timeout.ShouldBe(TimeSpan.FromHours(72));
        Row(HandPlain(jobs, Sleep(63))).Kept.ShouldBeNull();
        Row(HandPlain(jobs, Sleep(64))).Timeout.ShouldBe(JobRunner.DefaultTimeout);
    }

    [Fact]
    public void ALongerTimeoutIsRefusedAndEightHoursStaysTheCapOfEveryOtherJob()
    {
        var (jobs, _, _) = Quiet();

        RunWith(jobs, [Verbs.KeepArg], Sleep(60), (long)TimeSpan.FromHours(73).TotalSeconds).Error.ShouldNotBeNull().ShouldContain("72 hours");
        RunWith(jobs, [], Sleep(60), (long)TimeSpan.FromHours(9).TotalSeconds).Error.ShouldNotBeNull().ShouldContain("8 hours");
    }

    [Fact]
    public void KeepIsRefusedWithAloneOrGuiAndFromAFlightsOrPrsSession()
    {
        var (jobs, _, _) = Quiet();

        RunWith(jobs, [Verbs.KeepArg, Verbs.AloneArg], Sleep(60)).Error.ShouldNotBeNull().ShouldContain(Verbs.KeepArg);
        RunWith(jobs, [Verbs.GuiArg, Verbs.KeepArg], Sleep(60)).Error.ShouldNotBeNull().ShouldContain(Verbs.KeepArg);
        foreach (var role in new[] { SessionRole.Worker, SessionRole.Reviewer, SessionRole.Planner, SessionRole.Fixer })
        {
            _state.PutSession(new SessionRow
            {
                Id = "f1" + (int)role, SessionId = "f1" + (int)role + "-0000-4000-8000-000000000000", Name = "se1-" + role, Kind = SessionKind.Background, Cwd = _root,
                Role = role, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
            });
            RunWith(jobs, [Verbs.KeepArg], Sleep(60), target: Verbs.SessionTarget("f1" + (int)role)).Error.ShouldNotBeNull().ShouldContain("outlives its flight");
        }
        _state.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task AKeptJobTakesNoSlotNoRepoShareAndNoHeavyPlaceAndHoldsNoneBack()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        var (jobs, _, _) = Quiet();

        // One slot, one job per repo, one heavy at a time: a kept heavy job runs, and an ordinary heavy one runs beside it.
        var kept = HandKept(jobs, Heavy);
        await Until(kept, j => j.State == JobState.Running);
        var plain = HandPlain(jobs, Heavy.Replace("Name", "Other"));
        await Until(plain, j => j.State == JobState.Running);

        // And a second ordinary one waits for the first, not for the kept job: the slot, the repo share and the heavy place are the ordinary job's.
        var waiting = HandPlain(jobs, Heavy.Replace("Name", "Third"));
        var queued = Row(waiting);
        queued.State.ShouldBe(JobState.Queued);
        queued.Step.ShouldNotBeNull().ShouldNotContain(kept);

        // A second kept job starts beside both.
        var second = HandKept(jobs, Sleep(99));
        (await Until(second, j => j.State == JobState.Running)).Kept.ShouldNotBeNull();
        JobQueue.SlotsLine(_state.Jobs()).ShouldNotBeNull().ShouldStartWith("1 running of 1 slot");
    }

    [Fact]
    public async Task AKeptJobStartsWhateverTheFreeMemoryAndAnOrdinaryJobStartsBesideItAsWithNothingRunning()
    {
        var (jobs, _, _) = Quiet();
        jobs.MaxRunning = 2;
        jobs.MinFreeMemory = 8L << 30;
        _free = 1L << 30;

        var kept = HandKept(jobs, Sleep(60));
        await Until(kept, j => j.State == JobState.Running);
        // Nothing but a kept job runs, so the memory rule sees an empty node and starts the head, as it does with only a process outside pilot.
        var head = HandPlain(jobs, Sleep(61));
        await Until(head, j => j.State == JobState.Running);
        // With an ordinary job running too, the memory rule holds the next as always.
        var next = HandPlain(jobs, Sleep(62));
        Row(next).State.ShouldBe(JobState.Queued);
        Row(next).Step.ShouldNotBeNull().ShouldContain("free memory");
    }

    [Fact]
    public async Task ABenchmarkStillRunsAloneWaitingForAKeptJobAndNamingIt()
    {
        var (jobs, _, _) = Quiet();
        var kept = HandKept(jobs, Sleep(60));
        await Until(kept, j => j.State == JobState.Running);

        var bench = Hand(jobs, [Verbs.AloneArg], Sleep(61));

        var row = Row(bench);
        row.State.ShouldBe(JobState.Queued);
        row.Step.ShouldNotBeNull().ShouldContain($"kept job {kept} is running, may run");
        row.Step.ShouldNotBeNull().ShouldContain("other jobs run meanwhile");
    }

    [Fact]
    public async Task ASiblingHoldStillAppliesToAKeptJob()
    {
        var (jobs, _, _) = Quiet();
        jobs.SiblingsOf = job => job.Command.Contains("shared", StringComparison.Ordinal) ? ["C:/clones/Lib"] : [];
        var first = HandPlain(jobs, Sleep(60) + "; echo shared");
        await Until(first, j => j.State == JobState.Running);

        var kept = HandKept(jobs, Sleep(61) + "; echo shared");

        Row(kept).State.ShouldBe(JobState.Queued);
        Row(kept).Step.ShouldNotBeNull().ShouldContain(first);
    }

    [Fact]
    public async Task TheQueueHolderAndSlotsLinesLeaveAKeptJobOut()
    {
        var (jobs, _, _) = Quiet();
        var kept = HandKept(jobs, Sleep(60));
        await Until(kept, j => j.State == JobState.Running);
        var running = HandPlain(jobs, Sleep(61));
        await Until(running, j => j.State == JobState.Running);
        var waiting = HandPlain(jobs, Sleep(62));
        Row(waiting).State.ShouldBe(JobState.Queued);

        JobQueue.Holder(_state.Jobs(), DateTimeOffset.UtcNow).ShouldNotBeNull().Job.Id.ShouldBe(running);
        JobQueue.SlotsLine(_state.Jobs()).ShouldNotBeNull().ShouldStartWith("1 running of 1 slot");

        // Only a kept job running: it holds no queue.
        jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(running), Who = "owner" });
        jobs.Dispatch(new JobRunner.Withdrawn(waiting, "owner"));
        var onlyKept = _state.Jobs().Where(j => j.Id == kept || j.State == JobState.Queued).ToList();
        JobQueue.Holder([.. onlyKept, Row(kept) with { Id = "jx", Kept = null, State = JobState.Queued }], DateTimeOffset.UtcNow).ShouldBeNull();
    }

    [Fact]
    public async Task WhatAnotherMachineAskedForEndsWithItAKeptJobTooAndNothingElseDoes()
    {
        var (jobs, _, _) = Quiet();
        jobs.MaxRunning = 1;
        string From(string? machine, string command, params string[] flags)
        {
            var id = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [.. flags, _root, "0", command], Who = "SE1/gui", Machine = machine }).Made.ShouldNotBeNull();
            jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == id)));
            return id;
        }
        var (kept, runs, waits) = (From("its key", Sleep(60), Verbs.KeepArg), From("its key", Sleep(61)), From("its key", Sleep(62)));
        var (own, others) = (From(null, Sleep(63)), From("another key", Sleep(64)));
        await Until(kept, j => j.State == JobState.Running);
        await Until(runs, j => j.State == JobState.Running);
        Row(waits).State.ShouldBe(JobState.Queued);

        jobs.CancelFrom("its key", "the end of SE1's grant").ShouldBe([kept, runs, waits], ignoreOrder: true);

        jobs.Dispatch(new JobRunner.Withdrawn(waits, "the end of SE1's grant"));
        foreach (var id in new[] { kept, runs, waits })
        {
            await Until(id, j => j.State == JobState.Cancelled);
        }
        new[] { own, others }.Select(id => Row(id).State).ShouldAllBe(s => s == JobState.Running || s == JobState.Queued);
    }

    [Fact]
    public async Task ASessionStopALandingAndAQueueDropLeaveAKeptJobAloneAndCancelEndsIt()
    {
        PutAdHoc("ad000001");
        var (jobs, _, _) = Quiet();
        jobs.SiblingsOf = job => job.Command.Contains("shared", StringComparison.Ordinal) ? ["C:/clones/Lib"] : [];
        var kept = HandKept(jobs, Sleep(60), target: Verbs.SessionTarget("ad000001"));
        await Until(kept, j => j.State == JobState.Running);
        _state.PutJob(Row(kept) with { Flight = "TIA1" });
        var plain = HandPlain(jobs, Sleep(62) + "; echo shared");
        await Until(plain, j => j.State == JobState.Running);
        // A kept job of the same session, held in the queue by the sibling hold behind the plain job.
        var queuedKept = HandKept(jobs, Sleep(64) + "; echo shared", target: Verbs.SessionTarget("ad000001"));
        Row(queuedKept).State.ShouldBe(JobState.Queued);

        jobs.CancelOwnedBy(["ad000001"], "session stop").ShouldBe(0);
        jobs.CancelFor("TIA1", ["ad000001"], "landing").ShouldBe(0);
        jobs.CancelRunningFor("TIA1", "hold").ShouldBe(0);
        jobs.DropQueuedOf(["ad000001"], "replaced").ShouldBe(0);
        Row(kept).State.ShouldBe(JobState.Running);
        Row(queuedKept).State.ShouldBe(JobState.Queued);

        // Only its own cancel ends it, and the owner is told as of any job's end.
        jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(kept), Who = "owner" }).Ok.ShouldBeTrue();
        var ended = await Until(kept, j => j.EndedAt is not null);
        ended.State.ShouldBe(JobState.Cancelled);
        ended.Error.ShouldNotBeNull().ShouldContain("cancelled by owner");
    }

    [Fact]
    public async Task ItsOwnTimeoutEndsAKeptJobPastEightHours()
    {
        var (jobs, clock, _) = Quiet();
        var kept = HandKept(jobs, Sleep(60), (long)TimeSpan.FromHours(10).TotalSeconds);
        await Until(kept, j => j.State == JobState.Running);

        clock.Advance(TimeSpan.FromHours(9));
        Row(kept).State.ShouldBe(JobState.Running);

        clock.Advance(TimeSpan.FromHours(1.5));
        var ended = await Until(kept, j => j.EndedAt is not null);
        ended.Error.ShouldNotBeNull().ShouldStartWith("stopped after its timeout");
    }

    [Fact]
    public async Task AKeptJobRaisesNoIdleCardAndNoLongJobRingWhileAnOrdinaryOneDoes()
    {
        var (jobs, clock, cpu) = Quiet();
        var kept = HandKept(jobs, Sleep(60));
        await Until(kept, j => j.State == JobState.Running);
        var plain = HandPlain(jobs, Sleep(61));
        await Until(plain, j => j.State == JobState.Running);
        HandPlain(jobs, Sleep(62));
        cpu[kept] = TimeSpan.FromSeconds(1);
        cpu[plain] = TimeSpan.FromSeconds(1);
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        clock.Advance(TimeSpan.FromMinutes(21));
        jobs.Dispatch(JobRunner.LookAgain.Instance);
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        // The ordinary job is rung for on both counts, as a control; the kept one on neither.
        IdleCards().Select(c => c.Subject).ShouldBe([Verbs.JobTarget(plain)]);
        _state.Cards(openOnly: true).Where(c => c.Kind == JobRunner.LongJobKind).Select(c => c.Subject).ShouldBe([Verbs.JobTarget(plain)]);
    }

    [Fact]
    public async Task ARowARecoveredRunnerReadsStaysKeptWithItsOwnTimeoutAndEveryExemption()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        var (first, clock, _) = Quiet();
        PutAdHoc("ad000001");
        var kept = HandKept(first, Heavy, (long)TimeSpan.FromHours(30).TotalSeconds, Verbs.SessionTarget("ad000001"));
        await Until(kept, j => j.State == JobState.Running);

        // The node restarts: a fresh runner on the same state and the same process table reads the running row and follows it on.
        var second = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), clock)
        {
            Launcher = Fake.ShouldNotBeNull(), FreeMemory = () => null, MaxRunning = 1, JobsPerRepo = 1, OneHeavyAtATime = true, SiblingsOf = _ => [],
        };
        Fake.ShouldNotBeNull().ShouldNotBeNull();
        await second.StartAsync(CancellationToken.None);
        try
        {
            await second.Recovered.WaitAsync(WaitCeiling, Ct);
            second.IsRunning(kept).ShouldBeTrue();
            Row(kept).Kept.ShouldNotBeNull();
            second.CountedRunning().ShouldBeEmpty();

            // Exempt as before: it holds no slot, repo share or heavy place, and a session stop leaves it.
            // A started runner takes the job from Run itself; a hand-made Dispatch beside its own dispatcher would race it.
            var plain = RunWith(second, [], Heavy.Replace("Name", "Other"), 0, Verbs.NodeTarget).Made.ShouldNotBeNull();
            await Until(plain, j => j.State == JobState.Running);
            second.CancelOwnedBy(["ad000001"], "session stop").ShouldBe(0);

            // Its own timeout (30 h) goes on past 8 h.
            clock.Advance(TimeSpan.FromHours(9));
            Row(kept).State.ShouldBe(JobState.Running);
            clock.Advance(TimeSpan.FromHours(22));
            var ended = await Until(kept, j => j.EndedAt is not null);
            ended.Error.ShouldNotBeNull().ShouldStartWith("stopped after its timeout");
        }
        finally
        {
            await second.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void JobsAndJobShowAKeptJobAsKept()
    {
        var row = new JobRow
        {
            Id = "j7", Command = "x", Cwd = _root, State = JobState.Running, LogPath = Path.Combine(_root, "j7.log"), Timeout = TimeSpan.FromHours(24), StartedAt = DateTimeOffset.UtcNow, Kept = new KeptJob(),
        };

        Pilot.Commands.PilotCommand.JobLine(row).ShouldContain("running kept");
        Pilot.Commands.PilotCommand.JobLine(row with { Kept = null }).ShouldNotContain("kept");
    }
}
