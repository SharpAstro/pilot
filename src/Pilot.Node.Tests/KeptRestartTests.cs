using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A kept job's restart and its two stops (PIL653): the options <c>--restart-if</c>, <c>--restarts</c> and <c>--stop-file</c> and their refusals, the restart
/// count the node reads from the wrapper's log lines, <c>stop-job</c> (its marker, its stop file, who asked), and the hard stop through <c>cancel-job</c>.
/// All on the in-memory launcher: the loop itself is the wrapper's, which JobShellTests runs on the real shell.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class KeptRestartTests : JobTestsBase
{
    public KeptRestartTests() : base(fakeLauncher: true)
    {
    }

    private CommandResult RunKept(string[] flags, string line = "sleep 60; echo slept", string target = Verbs.NodeTarget) =>
        _jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = target, Args = [.. flags, _root, "0", line], Who = "owner" });

    private static string[] Kept(params string[] more) => [Verbs.KeepArg, .. more];

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    private async Task<string> StartKept(params string[] flags)
    {
        var made = RunKept(Kept(flags));
        made.Ok.ShouldBeTrue(made.Error);
        await Until(made.Made.ShouldNotBeNull(), j => j.State == JobState.Running);
        return made.Made.ShouldNotBeNull();
    }

    private CommandResult Stop(string id, string who = "owner") =>
        _jobs.Stop(new CommandRequest { Verb = Verbs.StopJob, Target = Verbs.JobTarget(id), Who = who });

    private void PutOwner() => _state.PutSession(new SessionRow
    {
        Id = "ad000001", SessionId = "ad000001-0000-4000-8000-000000000000", Name = "my-session", Kind = SessionKind.Background, Cwd = _root,
        Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    });

    [Fact]
    public async Task TheOptionsAreStoredOnTheKeptRowAndCarriedToTheLauncher()
    {
        _jobs.KeptPause = TimeSpan.FromMilliseconds(10);
        var plain = await StartKept(Verbs.RestartIfArg, "test -f go");
        var given = await StartKept(Verbs.RestartIfArg, "test -f go", Verbs.RestartsArg, "5", Verbs.StopFileArg, "night/stop.txt");

        Row(plain).Kept.ShouldNotBeNull().ShouldSatisfyAllConditions(
            k => k.RestartIf.ShouldBe("test -f go"),
            k => k.MaxRestarts.ShouldBe(3),
            k => k.StopFile.ShouldBeNull());
        var stopFile = Path.GetFullPath("night/stop.txt", _root);
        Row(given).Kept.ShouldNotBeNull().ShouldSatisfyAllConditions(
            k => k.MaxRestarts.ShouldBe(5),
            k => k.StopFile.ShouldBe(stopFile));
        var loop = Fake.ShouldNotBeNull().Job(given).Launch.Loop.ShouldNotBeNull();
        loop.ShouldBe(new KeptLoop("test -f go", 5, KeptJob.MarkerOf(Row(given).LogPath), stopFile, TimeSpan.FromMilliseconds(10)));
    }

    [Fact]
    public async Task AKeptJobWithNoRestartOptionsHasNoLoop()
    {
        var id = await StartKept();

        Row(id).Kept.ShouldNotBeNull().RestartIf.ShouldBeNull();
        Fake.ShouldNotBeNull().Job(id).Launch.Loop.ShouldBeNull();
    }

    [Fact]
    public void EachOptionIsRefusedWithoutKeepAndRestartsWithoutRestartIf()
    {
        RunKept([Verbs.RestartIfArg, "true"]).Error.ShouldNotBeNull().ShouldContain(Verbs.KeepArg);
        RunKept([Verbs.RestartsArg, "2"]).Error.ShouldNotBeNull().ShouldContain(Verbs.KeepArg);
        RunKept([Verbs.StopFileArg, "stop"]).Error.ShouldNotBeNull().ShouldContain(Verbs.KeepArg);
        RunKept(Kept(Verbs.RestartsArg, "2")).Error.ShouldNotBeNull().ShouldContain(Verbs.RestartIfArg);
        RunKept(Kept(Verbs.RestartIfArg, "  ")).Error.ShouldNotBeNull().ShouldContain(Verbs.RestartIfArg);
        _state.Jobs().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("21")]
    [InlineData("many")]
    [InlineData("-1")]
    public void RestartsOutsideOneToTwentyAreRefused(string restarts)
    {
        RunKept(Kept(Verbs.RestartIfArg, "true", Verbs.RestartsArg, restarts)).Error.ShouldNotBeNull().ShouldContain("1 to 20");
        _state.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task TwentyRestartsIsTheMostAndAStopFileThatExistsIsRefusedSayingTheJobWouldStopAtOnce()
    {
        (await StartKept(Verbs.RestartIfArg, "true", Verbs.RestartsArg, "20")).ShouldNotBeNull();
        File.WriteAllText(Path.Combine(_root, "stop.txt"), "left over");

        var refused = RunKept(Kept(Verbs.StopFileArg, "stop.txt"));

        refused.Error.ShouldNotBeNull().ShouldContain("first safe point");
        _state.Jobs().Count().ShouldBe(1);
    }

    [Fact]
    public async Task TheRestartCountAndTheStepAreReadFromTheLogLinesAndJobLineShowsThem()
    {
        var id = await StartKept(Verbs.RestartIfArg, "true");
        Row(id).Kept.ShouldNotBeNull().Restarts.ShouldBeNull();

        Fake.ShouldNotBeNull().Job(id).Print(KeptJob.RestartLine(1, 3, 1));
        var one = await Until(id, j => j.Kept?.Restarts == 1);
        one.Step.ShouldBe("restart 1 of 3");
        Pilot.Commands.PilotCommand.JobLine(one).ShouldContain("restart 1 of 3");

        Fake.Job(id).Print("epoch 4");
        Fake.Job(id).Print(KeptJob.RestartLine(2, 3, 137));
        (await Until(id, j => j.Kept?.Restarts == 2)).Step.ShouldBe("restart 2 of 3");
    }

    [Fact]
    public async Task ARunnerThatRecoversTheRowReadsTheCountAgainFromTheLog()
    {
        var id = await StartKept(Verbs.RestartIfArg, "true");
        Fake.ShouldNotBeNull().Job(id).Print(KeptJob.RestartLine(1, 3, 1));
        await Until(id, j => j.Kept?.Restarts == 1);
        // Two more restarts while no node looked: the first node stops, the lines are written, the second node starts.
        await _jobs.StopAsync(CancellationToken.None);
        Fake.Job(id).Print(KeptJob.RestartLine(2, 3, 1));
        Fake.Job(id).Print(KeptJob.RestartLine(3, 3, 1));

        var second = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            Launcher = Fake, FreeMemory = () => null,
        };
        await second.StartAsync(CancellationToken.None);
        try
        {
            await second.Recovered.WaitAsync(WaitCeiling, Ct);
            var row = Row(id);
            row.State.ShouldBe(JobState.Running);
            row.Kept.ShouldNotBeNull().Restarts.ShouldBe(3);
            row.Step.ShouldBe("restart 3 of 3");
        }
        finally
        {
            await second.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StopWritesTheMarkerAndTheStopFileRecordsWhoAskedAndLeavesTheJobRunning()
    {
        var id = await StartKept(Verbs.RestartIfArg, "true", Verbs.StopFileArg, "night/stop.txt");
        var kept = Row(id).Kept.ShouldNotBeNull();

        var stopped = Stop(id, "owner");

        stopped.Ok.ShouldBeTrue(stopped.Error);
        stopped.Way.ShouldNotBeNull().ShouldContain("next safe point");
        var marker = KeptJob.MarkerOf(Row(id).LogPath);
        var row = Row(id);
        row.State.ShouldBe(JobState.Running);
        row.Kept.ShouldNotBeNull().StopAskedBy.ShouldBe("owner");
        var at = row.Kept.StopAskedAt.ShouldNotBeNull();
        var text = KeptJob.StopText("owner", at);
        text.ShouldStartWith("stop asked by owner at ");
        File.ReadAllText(marker).ShouldBe(text);
        File.ReadAllText(kept.StopFile.ShouldNotBeNull()).ShouldBe(text);
        row.Step.ShouldBe("stop asked by owner");
        Pilot.Commands.PilotCommand.JobLine(row).ShouldContain("stop asked by owner");
        // Asked again, it says who asked first and writes nothing anew.
        Stop(id, "someone").Way.ShouldNotBeNull().ShouldContain("owner");
        Row(id).Kept.ShouldNotBeNull().StopAskedBy.ShouldBe("owner");
    }

    [Fact]
    public async Task WithoutAStopFileTheReplySaysTheCurrentRunGoesOnAndNoRestartFollows()
    {
        var id = await StartKept(Verbs.RestartIfArg, "true");

        var stopped = Stop(id);

        stopped.Ok.ShouldBeTrue(stopped.Error);
        stopped.Way.ShouldNotBeNull().ShouldContain("goes on to its end and no restart follows");
        File.Exists(KeptJob.MarkerOf(Row(id).LogPath)).ShouldBeTrue();
    }

    [Fact]
    public async Task AStopIsRefusedForAKeptJobWithNoRestartLoopAndNoStopFile()
    {
        var id = await StartKept();

        var stopped = Stop(id);

        stopped.Ok.ShouldBeFalse();
        stopped.Error.ShouldNotBeNull().ShouldContain("no safe point");
        Row(id).Kept.ShouldNotBeNull().StopAskedBy.ShouldBeNull();
    }

    [Fact]
    public async Task AJobEndedAtItsSafePointIsToldSoAndTheNodeRemovesItsMarkerAndItsOwnStopFile()
    {
        PutOwner();
        var made = RunKept(Kept(Verbs.RestartIfArg, "true", Verbs.StopFileArg, "stop.txt"), target: Verbs.SessionTarget("ad000001"));
        var id = made.Made.ShouldNotBeNull();
        await Until(id, j => j.State == JobState.Running);
        Stop(id, "owner").Ok.ShouldBeTrue();
        var marker = KeptJob.MarkerOf(Row(id).LogPath);
        var stopFile = Row(id).Kept.ShouldNotBeNull().StopFile.ShouldNotBeNull();
        File.Exists(marker).ShouldBeTrue();
        File.Exists(stopFile).ShouldBeTrue();

        // The line reaches its safe point and exits 0; the wrapper does not restart it.
        Fake.ShouldNotBeNull().Exit(id, 0);
        var ended = await Ended(id);

        ended.State.ShouldBe(JobState.Succeeded);
        _said.Single().Args[0].ShouldContain("stopped at its safe point, asked by owner");
        File.Exists(marker).ShouldBeFalse();
        File.Exists(stopFile).ShouldBeFalse();
    }

    [Fact]
    public async Task AStopFileTheLineRewroteIsLeftAlone()
    {
        var id = await StartKept(Verbs.StopFileArg, "stop.txt");
        Stop(id).Ok.ShouldBeTrue();
        var stopFile = Row(id).Kept.ShouldNotBeNull().StopFile.ShouldNotBeNull();
        File.WriteAllText(stopFile, "stopping at step 400, checkpoint written");

        Fake.ShouldNotBeNull().Exit(id, 0);
        await Until(id, j => j.EndedAt is not null);

        File.ReadAllText(stopFile).ShouldBe("stopping at step 400, checkpoint written");
        File.Exists(KeptJob.MarkerOf(Row(id).LogPath)).ShouldBeFalse();
    }

    [Fact]
    public async Task StopIsRefusedForAJobThatIsNotKeptOrNotRunningNamingCancel()
    {
        var plain = _jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [_root, "0", Sleep(60)], Who = "owner" }).Made.ShouldNotBeNull();
        await Until(plain, j => j.State == JobState.Running);
        Stop(plain).Error.ShouldNotBeNull().ShouldContain($"pilot job {plain} cancel");

        var kept = await StartKept();
        Fake.ShouldNotBeNull().Exit(kept, 0);
        await Until(kept, j => j.EndedAt is not null);
        Stop(kept).Error.ShouldNotBeNull().ShouldContain($"pilot job {kept} cancel");
        File.Exists(KeptJob.MarkerOf(Row(kept).LogPath)).ShouldBeFalse();

        Stop("j999").Error.ShouldNotBeNull().ShouldContain("no job");
    }

    [Fact]
    public async Task CancelEndsAKeptJobThroughItsGroup()
    {
        PutOwner();
        var made = RunKept(Kept(Verbs.RestartIfArg, "true"), target: Verbs.SessionTarget("ad000001"));
        var id = made.Made.ShouldNotBeNull();
        await Until(id, j => j.State == JobState.Running);

        _jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(id), Who = "owner" }).Ok.ShouldBeTrue();
        var ended = await Ended(id);

        ended.State.ShouldBe(JobState.Cancelled);
        ended.Error.ShouldNotBeNull().ShouldContain("cancelled by owner");
        // The restart loop lives in the job's wrapper, which the fake does not run, so a start count
        // here would prove nothing: the group's termination and the freed slot are the proof.
        Fake.ShouldNotBeNull().Terminated.ShouldContain(id);
        _jobs.CountedRunning().ShouldBeEmpty();
    }

    [Fact]
    public void TheRestartLineIsReadBackAndOnlyThatLine()
    {
        KeptJob.TryReadRestart(KeptJob.RestartLine(2, 20, 137), out var k, out var n).ShouldBeTrue();
        (k, n).ShouldBe((2, 20));
        KeptJob.TryReadRestart("pilot: kept job restart x of 3 after exit 1", out _, out _).ShouldBeFalse();
        KeptJob.TryReadRestart("restart 1 of 3", out _, out _).ShouldBeFalse();
        KeptJob.TryReadRestart(string.Create(CultureInfo.InvariantCulture, $"epoch {1}"), out _, out _).ShouldBeFalse();
    }
}
