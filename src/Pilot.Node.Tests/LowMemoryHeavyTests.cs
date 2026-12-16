using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1396: below heavy-memory of free memory one heavy job runs on the whole machine, not one per repo. Above it, with memory
/// unreadable, or at 0 (off), another repo's heavy job runs beside as before. The free memory is a fake the test sets.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class LowMemoryHeavyTests : JobTestsBase
{
    private const long Gb = 1L << 30;

    public LowMemoryHeavyTests() : base(fakeLauncher: true)
    {
    }

    private string Repo(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        return path;
    }

    private string HandIn(JobRunner jobs, string cwd, string command)
    {
        var id = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/a1b2c3d4", Args = [cwd, "0", command], Who = "se1-tia1-parser" }).Made.ShouldNotBeNull();
        // No Dispatch by hand: the base's runner is started, and its own loop takes the job (two threads in StartWhatCan raced).
        return id;
    }

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    /// <summary>Runs a pilot heavy, hands in a LAN.Lib heavy, and returns both ids once the first runs.</summary>
    private async Task<(string First, string Other, Func<string, Task> Gone)> TwoRepos(long? free, long floorGb)
    {
        // The base's runner, not Idle(): it reads the free memory from _free.
        var jobs = _jobs;
        Task Gone(string id)
        {
            jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(id), Who = "controller" });
            return Until(id, j => j.EndedAt is not null);
        }
        jobs.MaxRunning = 4;
        jobs.SiblingsOf = _ => [];
        jobs.HeavyMemoryFloor = floorGb * Gb;
        _free = free;
        var first = HandIn(jobs, Repo("pilot"), $"{Sleep(30)}; dotnet build Pilot.slnx -c Release");
        await Until(first, j => j.State == JobState.Running);
        var other = HandIn(jobs, Repo("LAN.Lib"), $"{Sleep(30)}; dotnet build LAN.Lib.slnx -c Release");
        return (first, other, Gone);
    }

    [Fact]
    public async Task BelowTheThresholdAnotherReposHeavyJobWaitsNamingTheRunningOneAndTheFreeMemory()
    {
        var (first, other, gone) = await TwoRepos(2 * Gb, 4);

        // The started runner's loop takes the job a moment after it is handed in: wait for the step it sets, not for the clock.
        await Until(other, j => j.Step is not null);
        Row(other).State.ShouldBe(JobState.Queued);
        var step = Row(other).Step.ShouldNotBeNull();
        step.ShouldContain(first);
        step.ShouldContain("memory is low");
        step.ShouldContain(MemoryEstimate.Gigabytes(2 * Gb), Case.Sensitive);
        step.ShouldContain(MemoryEstimate.Gigabytes(4 * Gb), Case.Sensitive);

        await gone(first);
    }

    [Fact]
    public async Task AboveTheThresholdAnotherReposHeavyJobRunsBeside()
    {
        var (first, other, gone) = await TwoRepos(8 * Gb, 4);

        await Until(other, j => j.State == JobState.Running);

        await gone(first);
        await gone(other);
    }

    [Fact]
    public async Task MemoryThatCannotBeReadHoldsNothing()
    {
        var (first, other, gone) = await TwoRepos(null, 4);

        await Until(other, j => j.State == JobState.Running);

        await gone(first);
        await gone(other);
    }

    [Fact]
    public async Task ZeroTurnsTheRuleOff()
    {
        var (first, other, gone) = await TwoRepos(2 * Gb, 0);

        await Until(other, j => j.State == JobState.Running);

        await gone(first);
        await gone(other);
    }
}
