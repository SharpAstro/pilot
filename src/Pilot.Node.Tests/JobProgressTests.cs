using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #262: a running job carries one progress reading, filled by readers behind one plugin point (the job's own report lines, the test results of #263,
/// a dotnet build's projects), and every page and the CLI say it in one wording.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobProgressTests() : JobTestsBase(fakeLauncher: true)
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch.AddHours(5);

    private static JobProgress? Reported(params string[] lines)
    {
        var reader = new ReportedProgress();
        foreach (var line in lines)
        {
            reader.Read(line, At);
        }
        return reader.Current;
    }

    private static JobRow Job(string id, string command, JobState state, JobProgress? progress = null, DateTimeOffset? ended = null) => new()
    {
        Id = id, Command = command, Cwd = "/r", State = state, LogPath = "/r/" + id + ".log", Timeout = TimeSpan.FromMinutes(30),
        StartedAt = DateTimeOffset.UnixEpoch, EndedAt = ended, Progress = progress,
    };

    [Fact]
    public void DoneOfTotalWithAUnitAndAState()
    {
        var progress = Reported("pilot: progress 412/512 frames: stacking M42").ShouldNotBeNull();

        (progress.Done, progress.Total, progress.Unit, progress.State, progress.Source).ShouldBe((412, 512, "frames", "stacking M42", JobProgress.SourceJob));
        progress.MovedAt.ShouldBe(At);
        progress.Words().ShouldBe("412/512 frames · stacking M42");
    }

    [Fact]
    public void APercentIsDoneOfOneHundred()
    {
        var progress = Reported("  pilot: progress 57%").ShouldNotBeNull();

        (progress.Done, progress.Total, progress.Unit).ShouldBe((57, 100, JobProgress.PercentUnit));
        progress.Words().ShouldBe("57%");
        Reported("pilot: progress 12.5%: solving").ShouldNotBeNull().Words().ShouldBe("12.5% · solving");
    }

    [Fact]
    public void DoneAloneAndDecimalsInTheInvariantCulture()
    {
        Reported("pilot: progress 3 epochs").ShouldNotBeNull().Words().ShouldBe("3 epochs");
        Reported("pilot: progress 3").ShouldNotBeNull().Words().ShouldBe("3");
        Reported("pilot: progress 1.5/4.25 gb").ShouldNotBeNull().Words().ShouldBe("1.5/4.25 gb");
    }

    [Fact]
    public void AStateAloneKeepsTheLastNumbersAndMovesWhenItChanges()
    {
        var reader = new ReportedProgress();
        reader.Read("pilot: progress 10/20 frames", At);
        reader.Read("pilot: state calibrating", At.AddSeconds(5));
        var changed = reader.Current.ShouldNotBeNull();
        reader.Read("pilot: state calibrating", At.AddSeconds(9));

        changed.Words().ShouldBe("10/20 frames · calibrating");
        changed.MovedAt.ShouldBe(At.AddSeconds(5));
        reader.Current.ShouldNotBeNull().MovedAt.ShouldBe(At.AddSeconds(5), "the same state again moved nothing");
        Reported("pilot: state waiting for the mount").ShouldNotBeNull().Words().ShouldBe("waiting for the mount");
    }

    [Theory]
    [InlineData("pilot: progress")]
    [InlineData("pilot: progress many")]
    [InlineData("pilot: progress 12/")]
    [InlineData("pilot: progress 1,5/3 frames")]
    [InlineData("pilot: progress 3 two words")]
    [InlineData("pilot: progress 3 frames:")]
    [InlineData("pilot: state")]
    [InlineData("pilot: progress 10%%")]
    [InlineData("see pilot: progress 3/4 frames")]
    [InlineData("pilot: progressing 3/4")]
    public void AMalformedOrMidLineReportIsNoReportAndStaysAPlainLine(string line)
    {
        Reported(line).ShouldBeNull();
        ReportedProgress.IsReport(line).ShouldBeFalse();
    }

    [Fact]
    public void TheJobsOwnReportWinsOverTheTestsAndTheTestsOverTheBuild()
    {
        var job = Job("j1", "dotnet test", JobState.Running);
        var tests = new TestProgress { ExpectedTotal = 496 };
        var readers = new JobProgressReaders(tests, job, []);

        readers.Read("  Pilot.Contracts -> /r/bin/Pilot.Contracts.dll", At);
        readers.Current.ShouldNotBeNull().Source.ShouldBe(JobProgress.SourceBuild);

        readers.Read("  Passed Pilot.Node.Tests.A.One [5 ms]", At);
        var byTests = readers.Current.ShouldNotBeNull();
        (byTests.Source, byTests.Words()).ShouldBe((JobProgress.SourceTests, "1/496 tests"));

        readers.Read("pilot: progress 412/512 frames: stacking M42", At);
        readers.Current.ShouldNotBeNull().Words().ShouldBe("412/512 frames · stacking M42");
        tests.Done.ShouldBe(1, "the tests reader keeps counting for the row's TestsDone");
    }

    [Fact]
    public void TheBuildReaderCountsEachProjectOnceWithTheLastEndedRunsCountAsTheTotal()
    {
        const string command = "dotnet build Pilot.slnx -c Release";
        var at = DateTimeOffset.UnixEpoch;
        JobRow[] jobs =
        [
            Job("j1", command, JobState.Succeeded, new JobProgress { Done = 5, Source = JobProgress.SourceBuild }, at.AddHours(1)),
            Job("j2", command, JobState.Succeeded, new JobProgress { Done = 7, Source = JobProgress.SourceBuild }, at.AddHours(2)),
            Job("j3", command, JobState.Failed, null, at.AddHours(3)),
            Job("j4", "dotnet build other", JobState.Succeeded, new JobProgress { Done = 2, Source = JobProgress.SourceBuild }, at.AddHours(4)),
            Job("j5", command, JobState.Running, new JobProgress { Done = 3, Source = JobProgress.SourceBuild }),
        ];
        BuildProgress.Expected(jobs, command).ShouldBe(7);
        BuildProgress.Expected(jobs, "dotnet build nothing").ShouldBeNull();

        var reader = new BuildProgress(7);
        reader.Current.ShouldBeNull();
        foreach (var line in new[]
        {
            "  Determining projects to restore...",
            "  Pilot.Contracts -> /r/src/Pilot.Contracts/bin/Release/net10.0/Pilot.Contracts.dll",
            "  Pilot.Contracts -> /r/src/Pilot.Contracts/bin/Release/netstandard2.0/Pilot.Contracts.dll",
            "  Pilot.Node -> /r/src/Pilot.Node/bin/Release/net10.0/Pilot.Node.dll",
            "Build succeeded.",
        })
        {
            reader.Read(line, At);
        }

        var progress = reader.Current.ShouldNotBeNull();
        (progress.Done, progress.Total, progress.Unit, progress.Source).ShouldBe((2, 7, "projects", JobProgress.SourceBuild));
        progress.Words().ShouldBe("2/7 projects");
        new BuildProgress(null).Current.ShouldBeNull();
    }

    [Fact]
    public void AnArrowLineThatNamesNoAssemblyIsNoBuiltProject()
    {
        var reader = new BuildProgress(null);
        reader.Read("epoch -> 3", At);
        reader.Read("  stage -> stacking", At);
        reader.Current.ShouldBeNull("a line naming no .dll or .exe is no built project");

        reader.Read(@"  Proj -> C:\out\Proj.dll", At);
        reader.Read(@"  Proj -> C:\out\Proj.dll", At);
        reader.Current.ShouldNotBeNull().Done.ShouldBe(1, "an MSBuild output line counts its project once");
    }

    [Fact]
    public void TheWordsAreOneWordingForEveryReading()
    {
        var running = Job("j9", "x", JobState.Running);
        (running with { Progress = new JobProgress { Done = 412, Total = 512, Unit = "frames", State = "stacking M42" } }).ProgressSoFar().ShouldBe("412/512 frames · stacking M42");
        (running with { Progress = new JobProgress { Done = 57, Total = 100, Unit = JobProgress.PercentUnit } }).ProgressSoFar().ShouldBe("57%");
        (running with { Progress = new JobProgress { Done = 3, Unit = "epochs" } }).ProgressSoFar().ShouldBe("3 epochs");
        (running with { Progress = new JobProgress { Done = 600, Total = 512, Unit = "frames" } }).ProgressSoFar().ShouldBe("600 frames", "done past its total reads as done alone");
        (running with { Progress = new JobProgress { State = "waiting" } }).ProgressSoFar().ShouldBe("waiting");
        (running with { Progress = new JobProgress() }).ProgressSoFar().ShouldBeNull();
        running.ProgressSoFar().ShouldBeNull();
        (running with { State = JobState.Succeeded, Progress = new JobProgress { Done = 3, Unit = "epochs" } }).ProgressSoFar().ShouldBeNull("an ended job shows no progress");
        (running with { TestsDone = 312, TestsTotal = 496 }).ProgressSoFar().ShouldBe("312/496 tests", "a row from before the reading keeps the test words");
    }

    [Fact]
    public void ANonAsciiNumberIsNoReportAndNeverThrows()
    {
        Reported("pilot: progress \u0663/\u0664 frames").ShouldBeNull();
        Reported("pilot: progress \u0665\u0666%").ShouldBeNull();
        ReportedProgress.IsReport("pilot: progress \u0663/\u0664 frames").ShouldBeFalse();
    }

    [Fact]
    public void ATimeLeftThatCannotFitATimeSpanIsNoEstimate()
    {
        var now = DateTimeOffset.UnixEpoch.AddMinutes(21);
        var huge = Job("j8", "x", JobState.Running, new JobProgress { Done = 1, Total = 1_000_000_000, Unit = "bytes" });
        Should.NotThrow(() => huge.TimeLeft(now)).ShouldBeNull();
        huge.TimeLeftWords(now).ShouldBeNull();
        var infinite = Job("j7", "x", JobState.Running, new JobProgress { Done = 1, Total = double.PositiveInfinity, Unit = "bytes" });
        infinite.TimeLeft(now).ShouldBeNull();
    }

    [Fact]
    public void AReportLineIsNeverTheStep()
    {
        ReportedProgress.IsReport("pilot: progress 3/4 frames").ShouldBeTrue();
        ReportedProgress.IsReport("   pilot: progress 57%: solving").ShouldBeTrue();
        ReportedProgress.IsReport("pilot: state stacking").ShouldBeTrue();
        ReportedProgress.IsReport("Restore step 1 done").ShouldBeFalse();
    }

    /// <summary>
    /// A job that prints nothing, once its watch has looked at its tree (<see cref="JobTestsBase.LookAgain"/>): the watch set its step clock
    /// before that look, so the test prints each line only after it has seen the state the line before led to, and no order of the watch's
    /// Follow, the fake's print and the test's advance changes what a line meets.
    /// </summary>
    private async Task<(Clock Clock, FakeJobLauncher.FakeJob Job, string Id)> RunsAndLooked()
    {
        UseFake();
        var (jobs, clock, _, _) = Idle(cpuRead: NoteLook);
        clock.VirtualTimers = true;
        jobs.Say = (command, _) => Task.FromResult(_state.Complete(command, null));
        Fake.ShouldNotBeNull().On(_ => true, FakeScript.Holds());
        var id = Hand(jobs, "stack M42");
        (await LookAgain(jobs, clock, id)).ShouldBeTrue($"job {id} ended before its watch looked at it: {_state.Jobs().Single(j => j.Id == id).State}");
        return (clock, Fake.Job(id), id);
    }

    [Fact]
    public async Task ARunningJobsRowCarriesTheReadingAfterAStepWriteAndTheEndedRowTheFinalOne()
    {
        var (clock, job, id) = await RunsAndLooked();
        JobRow Row() => _state.Jobs().Single(j => j.Id == id);

        // The first line read was a report line: it writes the reading on the rate limit and never becomes the step.
        job.Print("pilot: progress 100/512 frames: stacking M42");
        await AdvanceUntil(clock, When(() => Row().ProgressSoFar() == "100/512 frames · stacking M42", "the first report line never wrote its reading to the row"), TimeSpan.FromSeconds(11));
        (Row().Step ?? "").ShouldNotContain("pilot: progress", Case.Insensitive, "a report line is never the step");

        // A plain line is a step only past StepEvery since the last write (a line read inside the limit is none, and is not kept pending),
        // so the clock is moved past it first and the line printed after. The step write carries the reading so far, 100/512.
        clock.Advance(TimeSpan.FromSeconds(11));
        job.Print("Registered frame 100");
        await AdvanceUntil(clock, When(() => Row().Step == "Registered frame 100", "no step write carried the reading"), TimeSpan.FromSeconds(1));
        Row().ProgressSoFar().ShouldBe("100/512 frames · stacking M42", "the step write carries the reading read so far (the order-free version prints the later line only after this write, so it no longer shows the later line is left out)");

        job.Print("pilot: progress 412/512 frames: stacking M42");
        Fake.ShouldNotBeNull().Exit(id, 0);
        await AdvanceUntil(clock, When(() => Row() is { EndedAt: not null, Told: true }, "the job never ended told"), TimeSpan.FromSeconds(1));

        var ended = Row();
        ended.State.ShouldBe(JobState.Succeeded);
        ended.Progress.ShouldNotBeNull().Words().ShouldBe("412/512 frames · stacking M42");
        ended.Step.ShouldBe("Registered frame 100");
        ended.ProgressSoFar().ShouldBeNull();
    }
}
