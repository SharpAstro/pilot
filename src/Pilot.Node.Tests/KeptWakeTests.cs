using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A kept job wakes whoever follows it (PIL653): <c>follow-job</c> re-owns it, each restart is told once, a file's last line matching a pattern wakes once
/// per line, and a kept job that ends with nobody following raises one card a follow closes. All on the in-memory launcher, a fake say and temp files.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class KeptWakeTests : JobTestsBase
{
    private const string Mine = "ad000001", Yours = "ad000002";

    public KeptWakeTests() : base(fakeLauncher: true)
    {
        _jobs.WakeEvery = TimeSpan.FromMilliseconds(10);
    }

    private void PutSession(string id, string name, SessionRole role = SessionRole.AdHoc) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = _root,
        Role = role, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    });

    private JobRow Row(string id) => _state.Jobs().Single(j => j.Id == id);

    private async Task<string> StartKept(string? owner, params string[] flags)
    {
        var made = _jobs.Run(new CommandRequest
        {
            Verb = Verbs.Run, Target = owner is null ? Verbs.NodeTarget : Verbs.SessionTarget(owner),
            Args = [Verbs.KeepArg, .. flags, _root, "0", "sleep 60; echo slept"], Who = "owner",
        });
        made.Ok.ShouldBeTrue(made.Error);
        await Until(made.Made.ShouldNotBeNull(), j => j.State == JobState.Running);
        return made.Made.ShouldNotBeNull();
    }

    private CommandResult Follow(string id, string? session) =>
        _jobs.FollowJob(new CommandRequest { Verb = Verbs.FollowJob, Target = Verbs.JobTarget(id), Args = session is null ? [] : [session], Who = "me" });

    private string[] Said() => [.. _said.Select(c => c.Args[0])];

    private Task SaidCount(int count) => When(() => _said.Count >= count, $"{count} says");

    [Fact]
    public async Task FollowMakesTheSessionTheOwnerAndTheNextEndGoesToIt()
    {
        PutSession(Mine, "first");
        PutSession(Yours, "second");
        var id = await StartKept(Mine);

        var followed = Follow(id, Yours);

        followed.Ok.ShouldBeTrue(followed.Error);
        followed.Way.ShouldNotBeNull().ShouldContain("no longer to first");
        Row(id).ShouldSatisfyAllConditions(r => r.Owner.ShouldBe(Yours), r => r.OwnerName.ShouldBe("second"));
        Follow(id, Yours).Way.ShouldNotBeNull().ShouldContain("already follow");

        Fake.ShouldNotBeNull().Exit(id, 0);
        await Ended(id);

        _said.Single().Target.ShouldBe(Verbs.SessionTarget(Yours));
    }

    [Fact]
    public async Task FollowOnAnEndedUntoldJobSaysHowItEndedAndMarksItTold()
    {
        PutSession(Yours, "second");
        var id = await StartKept(null);
        Fake.ShouldNotBeNull().Exit(id, 1);
        await Until(id, j => j.EndedAt is not null);
        await When(() => _state.CardsOf(JobRunner.KeptEndedKind, Verbs.JobTarget(id)).Length == 1, "the card");

        var followed = Follow(id, Yours);

        followed.Ok.ShouldBeTrue(followed.Error);
        followed.Way.ShouldNotBeNull().ShouldContain("failed: exit 1");
        Row(id).ShouldSatisfyAllConditions(r => r.Told.ShouldBeTrue(), r => r.Owner.ShouldBe(Yours), r => r.ToldWay.ShouldBe("followed by second"));
        _state.CardsOf(JobRunner.KeptEndedKind, Verbs.JobTarget(id)).ShouldAllBe(c => c.State != CardState.Open);
        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task FollowIsRefusedFromATerminalForAJobThatIsNotKeptAndForAFlightsSession()
    {
        PutSession(Yours, "second");
        PutSession("a1b2c3d5", "se1-x-y", SessionRole.Worker);
        var kept = await StartKept(null);
        var plain = _jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [_root, "0", "sleep 60; echo slept"], Who = "owner" }).Made.ShouldNotBeNull();
        await Until(plain, j => j.State == JobState.Running);

        Follow(kept, null).Error.ShouldNotBeNull().ShouldContain("terminal");
        Follow(plain, Yours).Error.ShouldNotBeNull().ShouldContain("not a kept job");
        Follow(kept, "a1b2c3d5").Error.ShouldNotBeNull().ShouldContain("outlives a flight's session");
        Follow(kept, "nobody").Error.ShouldNotBeNull().ShouldContain("no session");
        Follow("j999", Yours).Error.ShouldNotBeNull().ShouldContain("no job");
        Row(kept).Owner.ShouldBeNull();
    }

    [Fact]
    public async Task ARestartIsToldOnceAndNotAgainAfterARunnerRecoversTheRow()
    {
        PutSession(Mine, "first");
        var id = await StartKept(Mine, Verbs.RestartIfArg, "true");
        Fake.ShouldNotBeNull().Job(id).Print(KeptJob.RestartLine(1, 3, 1));
        await SaidCount(1);
        Said().Single().ShouldStartWith($"Your kept job {id} restarted (1 of 3) after exit 1");
        Row(id).Kept.ShouldNotBeNull().RestartTold.ShouldBe(1);

        await _jobs.StopAsync(CancellationToken.None);
        Fake.Job(id).Print(KeptJob.RestartLine(2, 3, 1));
        var second = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            Launcher = Fake, FreeMemory = () => null, Say = (command, _) => { _said.Enqueue(command); return Task.FromResult(_state.Complete(command, null)); },
        };
        await second.StartAsync(CancellationToken.None);
        try
        {
            await second.Recovered.WaitAsync(WaitCeiling, Ct);
            Row(id).Kept.ShouldNotBeNull().Restarts.ShouldBe(2);
            Fake.Job(id).Print(KeptJob.RestartLine(3, 3, 1));
            // Restart 2 happened while the node was down and was never told: the recovered runner tells it once, then 3, and nothing is told twice.
            await SaidCount(3);
            Said().Length.ShouldBe(3);
            Said()[1].ShouldStartWith($"Your kept job {id} restarted (2 of 3)");
            Said()[2].ShouldStartWith($"Your kept job {id} restarted (3 of 3)");
            Row(id).Kept.ShouldNotBeNull().RestartTold.ShouldBe(3);
        }
        finally
        {
            await second.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AMatchingLastLineWakesOncePerLineAndAnotherMatchWakesAgain()
    {
        PutSession(Mine, "first");
        var status = Path.Combine(_root, "status.txt");
        var id = await StartKept(Mine, Verbs.WakeWhenArg, "^(done:|FAILED)", Verbs.WakeFileArg, "status.txt");
        Row(id).Kept.ShouldNotBeNull().WakeFile.ShouldBe(status);

        File.WriteAllText(status, "epoch 1\n");
        File.WriteAllText(status, "epoch 1\nepoch 2\n\n");
        File.WriteAllText(status, "epoch 1\ndone: r21h_s0\n");
        await SaidCount(1);
        Said()[0].ShouldBe($"Your kept job {id}: status.txt's last line is now \"done: r21h_s0\" (it matches ^(done:|FAILED))");
        var woke = Row(id).Kept.ShouldNotBeNull();
        woke.WokeLine.ShouldBe("done: r21h_s0");
        woke.WokeAt.ShouldNotBeNull();

        File.WriteAllText(status, "epoch 1\ndone: r21h_s0\nepoch 3\n");
        File.WriteAllText(status, "epoch 1\ndone: r21h_s0\nepoch 3\nFAILED r22\n");
        await SaidCount(2);
        // The line that did not match and the one already woken for said nothing: the second say is the next match.
        Said().ShouldBe([Said()[0], $"Your kept job {id}: status.txt's last line is now \"FAILED r22\" (it matches ^(done:|FAILED))"]);
    }

    [Fact]
    public async Task ANodeRestartDoesNotWakeAgainForTheLineItWokeFor()
    {
        PutSession(Mine, "first");
        var status = Path.Combine(_root, "status.txt");
        var id = await StartKept(Mine, Verbs.WakeWhenArg, "^done:", Verbs.WakeFileArg, "status.txt");
        File.WriteAllText(status, "done: one\n");
        await SaidCount(1);

        await _jobs.StopAsync(CancellationToken.None);
        var second = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            Launcher = Fake.ShouldNotBeNull(), FreeMemory = () => null, WakeEvery = TimeSpan.FromMilliseconds(10),
            Say = (command, _) => { _said.Enqueue(command); return Task.FromResult(_state.Complete(command, null)); },
        };
        await second.StartAsync(CancellationToken.None);
        try
        {
            await second.Recovered.WaitAsync(WaitCeiling, Ct);
            File.WriteAllText(status, "done: two\n");
            await SaidCount(2);
            Said().ShouldBe([Said()[0], $"Your kept job {id}: status.txt's last line is now \"done: two\" (it matches ^done:)"]);
        }
        finally
        {
            await second.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WithNoFileTheJobsOwnLogIsRead()
    {
        PutSession(Mine, "first");
        var id = await StartKept(Mine, Verbs.WakeWhenArg, "^done:");
        Row(id).Kept.ShouldNotBeNull().WakeFile.ShouldBeNull();

        Fake.ShouldNotBeNull().Job(id).Print("done: from the log");
        await SaidCount(1);

        Said()[0].ShouldContain("its log's last line is now \"done: from the log\"");
    }

    [Fact]
    public void AnInvalidPatternAndTheWakeOptionsWithoutTheirPartnersAreRefused()
    {
        CommandResult Run(params string[] flags) =>
            _jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [.. flags, _root, "0", "sleep 60; echo slept"], Who = "owner" });

        Run(Verbs.KeepArg, Verbs.WakeWhenArg, "(unclosed").Error.ShouldNotBeNull().ShouldContain("regular expression");
        Run(Verbs.KeepArg, Verbs.WakeWhenArg, "  ").Error.ShouldNotBeNull().ShouldContain("pattern");
        Run(Verbs.KeepArg, Verbs.WakeFileArg, "status.txt").Error.ShouldNotBeNull().ShouldContain(Verbs.WakeWhenArg);
        Run(Verbs.WakeWhenArg, "done:").Error.ShouldNotBeNull().ShouldContain(Verbs.KeepArg);
        Run(Verbs.WakeFileArg, "status.txt").Error.ShouldNotBeNull().ShouldContain(Verbs.KeepArg);
        _state.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task AKeptJobThatEndsWithItsOwnerEndedRaisesOneCardAndAFollowClosesIt()
    {
        PutSession(Mine, "first");
        PutSession(Yours, "second");
        var id = await StartKept(Mine, Verbs.RestartIfArg, "true");
        Fake.ShouldNotBeNull().Job(id).Print(KeptJob.RestartLine(1, 3, 1));
        await Until(id, j => j.Kept?.Restarts == 1);
        _jobs.EndedForGood = session => session == Mine;
        _said.Clear();

        Fake.Exit(id, 1);
        await Ended(id);

        Row(id).ToldWay.ShouldBe("owner-ended");
        _said.ShouldBeEmpty();
        var card = _state.CardsOf(JobRunner.KeptEndedKind, Verbs.JobTarget(id)).Single();
        card.State.ShouldBe(CardState.Open);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Detail.ShouldNotBeNull().ShouldContain($"pilot job {id} follow");
        card.Detail.ShouldContain($"pilot job {id} log");
        card.Detail.ShouldContain("1 restart");

        Follow(id, Yours).Ok.ShouldBeTrue();

        _state.CardsOf(JobRunner.KeptEndedKind, Verbs.JobTarget(id)).Single().State.ShouldNotBe(CardState.Open);
        Row(id).ToldWay.ShouldBe("followed by second");
    }
}
