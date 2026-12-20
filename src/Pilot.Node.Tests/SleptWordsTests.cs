using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1889: a job that slept says so beside its run time awake, in the one wording of <see cref="JobRow.RanWords"/>, which the pages, <c>pilot jobs</c>
/// and the node's tells and tables share; a job that did not sleep says its awake time alone.
/// </summary>
public sealed class SleptWordsTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory("slept-words-").FullName;

    public void Dispose()
    {
        try
        {
            TestDirs.DeleteTree(_root);
        }
        catch (IOException)
        {
        }
    }

    private JobRow Row(TimeSpan ran, TimeSpan slept, bool ended = true) => new()
    {
        Id = "j1", Command = "echo hi", Cwd = _root, Owner = "w0000001", State = ended ? JobState.Succeeded : JobState.Running, ExitCode = ended ? 0 : null,
        LogPath = Path.Combine(_root, "j1.log"), Timeout = TimeSpan.FromHours(8), StartedAt = Start,
        EndedAt = ended ? Start + ran : null, SleptFor = slept,
    };

    [Fact]
    public void ASleptJobSaysItsAwakeTimeWithTheSleepBesideIt()
    {
        var row = Row(TimeSpan.FromMinutes(133), TimeSpan.FromMinutes(120));

        row.RanAwake(Start.AddDays(1)).ShouldBe(TimeSpan.FromMinutes(13));
        row.RanWords(Start.AddDays(1)).ShouldBe("13m 0s (slept 2h 0m)");
        row.SleptWords.ShouldBe("(slept 2h 0m)");
    }

    [Fact]
    public void ARunningSleptJobCountsToNowLessTheSleep()
    {
        Row(default, TimeSpan.FromHours(2), ended: false).RanWords(Start.AddMinutes(133)).ShouldBe("13m 0s (slept 2h 0m)");
    }

    [Fact]
    public void TheQueueHolderIsHeldForItsAwakeTimeOnly()
    {
        var running = Row(default, TimeSpan.FromHours(2), ended: false);
        JobRow[] jobs = [running, running with { Id = "j2", State = JobState.Queued, StartedAt = Start.AddMinutes(5) }];

        var (holder, held) = JobQueue.Holder(jobs, Start.AddMinutes(133)).ShouldNotBeNull();
        holder.Id.ShouldBe("j1");
        held.ShouldBe(TimeSpan.FromMinutes(13), "the two hours the machine slept are not time the job held the queue");
        JobQueue.HolderLine(jobs, Start.AddMinutes(133)).ShouldNotBeNull().ShouldEndWith("held for 13m 0s");
    }

    [Fact]
    public void AJobThatDidNotSleepSaysItsAwakeTimeAlone()
    {
        var row = Row(TimeSpan.FromMinutes(13), TimeSpan.Zero);

        row.RanWords(Start.AddDays(1)).ShouldBe("13m 0s");
        row.SleptWords.ShouldBeNull();
    }

    [Fact]
    public void ASleepLongerThanTheRunLeavesNoNegativeTime()
    {
        Row(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)).RanAwake(Start.AddDays(1)).ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void TheStaleLegTableAndPilotJobsSayTheSleepToo()
    {
        var row = Row(TimeSpan.FromMinutes(133), TimeSpan.FromMinutes(120));

        StaleLegs.Table([row], null, "dotnet test", readLogs: false).ShouldContain("13m 0s (slept 2h 0m)");
        global::Pilot.Commands.PilotCommand.JobLine(row).ShouldContain("13m 0s (slept 2h 0m)");
        global::Pilot.Commands.PilotCommand.JobLine(Row(TimeSpan.FromMinutes(13), TimeSpan.Zero)).ShouldNotContain("slept");
    }

    [Fact]
    public async Task TheTellOfASleptJobsEndNamesTheSleep()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        string? said = null;
        var jobs = new JobRunner(state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            Log = TextWriter.Null,
            Say = (command, _) =>
            {
                said = command.Args[0];
                return Task.FromResult(state.Complete(command, null, way: SayWays.Relayed));
            },
        };
        try
        {
            state.PutSession(new SessionRow
            {
                Id = "w0000001", SessionId = "w0000001-0000-4000-8000-000000000000", Name = "de1-tell-w1", Kind = SessionKind.Background, Cwd = _root,
                Role = SessionRole.Worker, Flight = "TELL1", Leg = "one", ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0, State = SessionState.Idle,
                LastResponseAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
            });
            var row = Row(TimeSpan.FromMinutes(133), TimeSpan.FromMinutes(120)) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-133), EndedAt = DateTimeOffset.UtcNow };
            state.PutJob(row);

            await jobs.TellAsync(row, TestContext.Current.CancellationToken);

            said.ShouldNotBeNull().ShouldContain("after 13m 0s (slept 2h 0m)");
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
        }
    }
}
