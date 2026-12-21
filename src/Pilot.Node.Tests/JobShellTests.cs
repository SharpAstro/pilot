using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A job says which shell ran it (pilot #697): <c>pwsh</c> on Windows, <c>git-bash &lt;path&gt;</c> for a bash line there, never
/// WSL's launcher; the row's <see cref="JobRow.Shell"/> and the first line of the log (<c>shell: …</c>) are the one text, and the
/// job's step stays the command's own last line.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobShellTests : JobTestsBase
{
    private static string FirstLine(string log) => log.Split('\n')[0].TrimEnd('\r');

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APwshJobsRowAndLogHeaderNameItsShell()
    {
        var made = Run(Echo("hello"));

        made.Ok.ShouldBeTrue(made.Error);
        var job = await Ended(made.Made.ShouldNotBeNull());
        var log = ReadLog(job.LogPath);
        (job.State, job.ExitCode).ShouldBe((JobState.Succeeded, 0), log);
        // Windows runs the line in pwsh; Linux in the shell the wrapper runs under.
        var expected = OperatingSystem.IsWindows() ? "pwsh" : DetachedShell.UnixShell();
        job.Shell.ShouldBe(expected);
        FirstLine(log).ShouldBe($"shell: {expected}");
        log.ShouldContain("hello");
        // The header is no progress: the step is what the command wrote last.
        job.Step.ShouldBe("hello");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABashCJobsRowAndLogHeaderNameGitBashAndItsResolvedPath()
    {
        if (!OperatingSystem.IsWindows() || GitBash.Resolve() is not { } gitBash)
        {
            return;
        }
        var made = Run("bash -c 'echo hi'");

        made.Ok.ShouldBeTrue(made.Error);
        var job = await Ended(made.Made.ShouldNotBeNull());
        var log = ReadLog(job.LogPath);
        (job.State, job.ExitCode).ShouldBe((JobState.Succeeded, 0), log);
        job.Shell.ShouldBe($"git-bash {gitBash}");
        FirstLine(log).ShouldBe($"shell: git-bash {gitBash}");
        job.Step.ShouldBe("hi");
    }

    [Fact]
    public void TheShellNameAndTheLogHeaderComeFromTheOneResolution()
    {
        ShellScript.ShellName(null).ShouldBe("pwsh");
        ShellScript.ShellName(@"C:\Program Files\Git\bin\bash.exe").ShouldBe(@"git-bash C:\Program Files\Git\bin\bash.exe");
        ShellScript.LogHeader("pwsh").ShouldBe("shell: pwsh");
        ShellScript.Windows("dotnet test", "j.ps1").ShouldBe(new ShellScript.WindowsLine("dotnet test", null, "pwsh"));
    }

    [Fact]
    public void ACommandLineShowsTheShellOnlyForAJobThatHasOne()
    {
        var row = new JobRow
        {
            Id = "j1", Command = "dotnet test", Cwd = "/r", State = JobState.Running, LogPath = "/l.log", Timeout = TimeSpan.FromHours(1),
            StartedAt = DateTimeOffset.UtcNow, Shell = @"git-bash C:\Program Files\Git\bin\bash.exe",
        };

        global::Pilot.Commands.PilotCommand.JobLine(row).ShouldContain(@"[git-bash C:\Program Files\Git\bin\bash.exe]");
        global::Pilot.Commands.PilotCommand.JobLine(row with { Shell = null }).ShouldNotContain("[");
    }

    [Fact]
    public void TheWorkerReviewerAndPlannerBriefsCarryTheOneLineJobShellRule()
    {
        var flight = new FlightRow
        {
            Code = "PIL697", Repo = "pilot", RepoPath = "/r/pilot", Issue = 697, Branch = "flight/pil697", Worktree = "/w/PIL697",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var leg = new LegRow { Flight = "PIL697", Name = "one", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };
        string[] briefs =
        [
            Briefs.For(flight, leg, [leg]),
            Briefs.Review(flight, [leg], new Briefs.PlaneState("", ""), "pilot"),
            Briefs.Plan(flight, [], "pilot"),
        ];

        Briefs.JobShellRule.ShouldNotContain("\n");
        foreach (var brief in briefs)
        {
            brief.ShouldContain("a check is given without a wrapper, and a job line headed `bash` or `sh` runs Git Bash (never WSL); calling dotnet directly is best.");
        }
    }

    private CommandResult RunKept(string line, string condition, int restarts, string? stopFile = null)
    {
        _jobs.KeptPause = TimeSpan.FromMilliseconds(200);
        string[] stop = stopFile is null ? [] : [Verbs.StopFileArg, stopFile];
        return _jobs.Run(new CommandRequest
        {
            Verb = Verbs.Run, Target = Verbs.NodeTarget, Who = "owner",
            Args = [Verbs.KeepArg, Verbs.RestartIfArg, condition, Verbs.RestartsArg, restarts.ToString(System.Globalization.CultureInfo.InvariantCulture), .. stop, _root, "120", line],
        });
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AKeptLineThatFailsRunsAgainWhileTheConditionSaysGoOnUpToTheCap()
    {
        var made = RunKept(Echo("ran", exit: 3), "exit 0", restarts: 1);

        made.Ok.ShouldBeTrue(made.Error);
        var job = await Ended(made.Made.ShouldNotBeNull());
        var log = ReadLog(job.LogPath);
        Count(log, "ran").ShouldBe(2, log);
        Count(log, "pilot: kept job restart").ShouldBe(1, log);
        log.ShouldContain("pilot: kept job restart 1 of 1 after exit 3");
        // The exit file holds the last run's code.
        (job.State, job.ExitCode).ShouldBe((JobState.Failed, 3), log);
        job.Kept.ShouldNotBeNull().Restarts.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AStopAskedWhileTheLineRunsEndsTheLoopAfterThatRunAndTheNodeRemovesItsMarker()
    {
        var made = RunKept("sleep 1; echo 'ran'; exit 1", "exit 0", restarts: 3);
        var id = made.Made.ShouldNotBeNull();
        await Until(id, j => j.State == JobState.Running);

        _jobs.Stop(new CommandRequest { Verb = Verbs.StopJob, Target = Verbs.JobTarget(id), Who = "owner" }).Ok.ShouldBeTrue();
        var job = await Ended(id);

        var log = ReadLog(job.LogPath);
        Count(log, "ran").ShouldBe(1, log);
        log.ShouldNotContain("pilot: kept job restart");
        File.Exists(KeptJob.MarkerOf(job.LogPath)).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AStopFileTheLineWroteEndsTheLoopAtOnce()
    {
        var stopFile = Path.Combine(_root, "stop.txt");
        var made = RunKept($"echo 'ran'; echo 'saved' > '{stopFile}'; exit 1", "exit 0", restarts: 3, stopFile: "stop.txt");

        var job = await Ended(made.Made.ShouldNotBeNull());

        var log = ReadLog(job.LogPath);
        Count(log, "ran").ShouldBe(1, log);
        log.ShouldNotContain("pilot: kept job restart");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AConditionThatExitsNonZeroEndsTheLoopAfterTheFirstRun()
    {
        var made = RunKept(Echo("ran", exit: 1), "exit 1", restarts: 3);

        var job = await Ended(made.Made.ShouldNotBeNull());

        var log = ReadLog(job.LogPath);
        Count(log, "ran").ShouldBe(1, log);
        log.ShouldNotContain("pilot: kept job restart");
        (job.State, job.ExitCode).ShouldBe((JobState.Failed, 1), log);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AKeptJobWhoseRestartIfIsABashLineRunsItsLineOnce()
    {
        if (OperatingSystem.IsWindows() && GitBash.Resolve() is null)
        {
            return;
        }
        var made = RunKept(Echo("ran", exit: 1), "bash -c 'exit 1'", restarts: 3);

        made.Ok.ShouldBeTrue(made.Error);
        var job = await Ended(made.Made.ShouldNotBeNull());
        var log = ReadLog(job.LogPath);
        Count(log, "ran").ShouldBe(1, log);
        log.ShouldNotContain("pilot: kept job restart");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AKeptJobWhoseRestartIfBashLineSaysGoOnRunsAgainSoItsShFileRan()
    {
        if (OperatingSystem.IsWindows() && GitBash.Resolve() is null)
        {
            return;
        }
        var made = RunKept(Echo("ran", exit: 3), "bash -c 'exit 0'", restarts: 1);

        made.Ok.ShouldBeTrue(made.Error);
        var job = await Ended(made.Made.ShouldNotBeNull());
        var log = ReadLog(job.LogPath);
        Count(log, "ran").ShouldBe(2, log);
        log.ShouldContain("pilot: kept job restart 1 of 1 after exit 3");
    }
}
