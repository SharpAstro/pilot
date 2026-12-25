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

    private ScriptReviewRow Reviewed(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return new ScriptReviewRow { Verdict = "run", Files = [new ScriptReviewFile { Path = path, Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) }] };
    }

    private CommandResult RunReviewed(string line, ScriptReviewRow review) =>
        _jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [_root, "120", line], Who = "owner" }, review);

    // Slow: only a real shell proves that the job's own check passes an unchanged file and that the script still finds its neighbours.
    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("pwsh -NoProfile -File job.ps1 7", "job.ps1", "param($n)\nWrite-Output \"arg $n\"\nGet-Content (Join-Path $PSScriptRoot 'neighbour.txt')\n")]
    [InlineData("bash job.sh 7", "job.sh", "echo \"arg $1\"\ncat \"$(dirname \"$0\")/neighbour.txt\"\n")]
    public async Task AnUnchangedReviewedScriptRunsWithItsArgumentsAndOneChangedAfterTheReviewRunsNothing(string line, string name, string text)
    {
        if (OperatingSystem.IsWindows() && name.EndsWith(".sh", StringComparison.Ordinal) && GitBash.Resolve() is null)
        {
            return;
        }
        File.WriteAllText(Path.Combine(_root, "neighbour.txt"), "from the neighbour\n");
        var review = Reviewed(name, text);

        var unchanged = await Ended(RunReviewed(line, review).Made.ShouldNotBeNull());

        var log = ReadLog(unchanged.LogPath);
        (unchanged.State, unchanged.ExitCode).ShouldBe((JobState.Succeeded, 0), log);
        log.ShouldContain("arg 7");
        log.ShouldContain("from the neighbour");

        File.AppendAllText(Path.Combine(_root, name), "# edited\n");
        var changed = await Ended(RunReviewed(line, review).Made.ShouldNotBeNull());

        var said = ReadLog(changed.LogPath);
        (changed.State, changed.ExitCode).ShouldBe((JobState.Failed, ScriptPin.ChangedExitCode), said);
        said.ShouldContain("is not the text the script review read, so nothing ran. Run it again to have it reviewed as it is now.");
        said.ShouldNotContain("arg 7");
        changed.Error.ShouldNotBeNull().ShouldContain(name);
    }

    // Slow: only a real shell and a real file handle prove that Windows refuses a write while the line runs.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnWindowsAReviewedScriptCannotBeWrittenWhileItsLineRuns()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var id = Guid.NewGuid().ToString("N");
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, $"pilot-pin-started-{id}");
        using var finish = new EventWaitHandle(false, EventResetMode.ManualReset, $"pilot-pin-finish-{id}");
        var review = Reviewed("job.ps1",
            $"$null = [System.Threading.EventWaitHandle]::OpenExisting('pilot-pin-started-{id}').Set()\n" +
            $"$null = [System.Threading.EventWaitHandle]::OpenExisting('pilot-pin-finish-{id}').WaitOne(120000)\n");
        var made = RunReviewed("pwsh -NoProfile -File job.ps1", review).Made.ShouldNotBeNull();
        started.WaitOne(WaitCeiling).ShouldBeTrue("the script never started");

        Should.Throw<IOException>(() => File.WriteAllText(Path.Combine(_root, "job.ps1"), "Write-Output 'other'\n"));

        finish.Set();
        var job = await Ended(made);
        job.State.ShouldBe(JobState.Succeeded, ReadLog(job.LogPath));
    }
}
