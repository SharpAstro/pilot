using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2015: a paused job says since which day, by whom and why, keeps it over a restart, drops it when the pause ends, and one left paused
/// for twelve hours raises one card. Fake launcher and process table, the test's clock, no real process.
/// </summary>
[Collection(JobsCollection.Name)]
public sealed class JobPauseTests() : JobTestsBase(fakeLauncher: true)
{
    private const string Why = "waits for the GPU; resume once the training job ends";

    private sealed record Held(JobRunner Jobs, Clock Clock, NodeState State, InMemoryJournal Journal, string Id);

    private JobRunner Runner(NodeState state, Clock clock, FakeJobLauncher fake, JobTreeTests.FakeTable table) =>
        new(state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), clock)
        {
            Launcher = fake,
            ProcessTable = table,
            FreeMemory = () => null,
            SiblingsOf = _ => [],
            CpuTable = _ => false,
        };

    // A node of its own on a journal the test can start a second node from, with one running job.
    private Held StartOne(string command = "sleep 60; echo slept")
    {
        var clock = new Clock();
        var journal = new InMemoryJournal();
        var state = new NodeState(journal, clock);
        state.PutSession(_state.Sessions().Single());
        var fake = new FakeJobLauncher(clock);
        var table = new JobTreeTests.FakeTable();
        var jobs = Runner(state, clock, fake, table);
        clock.Advanced = jobs.NudgeWatches;
        var id = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/a1b2c3d4", Args = [_root, "0", command], Who = "se1-tia1-parser" }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(state.Jobs().Single(j => j.Id == id)));
        var process = fake.Job(id);
        table.Add(process.Pid, 1, "pwsh", process.StartedAt);
        return new Held(jobs, clock, state, journal, id);
    }

    private static CommandResult Pause(Held held, string? why = Why, string who = "se1-tia1-parser") =>
        held.Jobs.Pause(new CommandRequest { Verb = Verbs.PauseJob, Target = Verbs.JobTarget(held.Id), Who = who, Why = why });

    private static CommandResult Resume(Held held) =>
        held.Jobs.Resume(new CommandRequest { Verb = Verbs.ResumeJob, Target = Verbs.JobTarget(held.Id), Who = "controller" });

    private static JobRow Row(Held held) => held.State.Jobs().Single(j => j.Id == held.Id);

    private static void Look(Held held, TimeSpan after)
    {
        held.Clock.Advance(after);
        held.Jobs.Dispatch(JobRunner.LookAgain.Instance);
    }

    private static CardRow[] Cards(NodeState state, bool openOnly = true) => [.. state.Cards(openOnly).Where(c => c.Kind == JobRunner.PausedKind)];

    // The base class's CancelAll waits on its own node: this one waits on the test's.
    private static async Task Cancel(Held held)
    {
        var (changes, feed) = StateChanges.Watch(held.State);
        using (feed)
        {
            held.Jobs.Cancel(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(held.Id), Who = "controller" });
            await changes.UntilAsync(() => Row(held).EndedAt is not null, WaitCeiling, Ct, $"job {held.Id} never ended");
        }
    }

    private static async Task Stop(Held held)
    {
        await Cancel(held);
        await held.Jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task APauseKeepsWhoAndWhyOnOneLineAndTheAnswerRepeatsTheReason()
    {
        var held = StartOne();

        var answer = Pause(held, "waits for the GPU;\r\n  resume once it is free");

        answer.Ok.ShouldBeTrue();
        answer.Way.ShouldBe("why: waits for the GPU; resume once it is free");
        var row = Row(held);
        (row.PausedBy, row.PausedWhy, row.PausedAt).ShouldBe(("se1-tia1-parser", "waits for the GPU; resume once it is free", (DateTimeOffset?)held.Clock.GetUtcNow()));

        await Stop(held);
    }

    [Fact]
    public async Task APauseWithNoReasonSaysWhoAlone()
    {
        var held = StartOne();

        Pause(held, "  ").Way.ShouldBeNull();

        Row(held).PausedWhy.ShouldBeNull();
        Row(held).PausedByWords().ShouldBe(" by se1-tia1-parser");

        await Stop(held);
    }

    [Fact]
    public async Task TheDateWhoAndWhyAreKeptOverARestartedNode()
    {
        var held = StartOne();
        var at = held.Clock.GetUtcNow();
        Pause(held);

        var restarted = new NodeState(held.Journal, held.Clock);

        var row = restarted.Jobs().Single(j => j.Id == held.Id);
        (row.PausedAt, row.PausedBy, row.PausedWhy).ShouldBe(((DateTimeOffset?)at, "se1-tia1-parser", Why));

        await Stop(held);
    }

    [Fact]
    public async Task ResumeClearsWhoAndWhy()
    {
        var held = StartOne();
        Pause(held);

        Resume(held).Ok.ShouldBeTrue();

        var row = Row(held);
        (row.PausedAt, row.PausedBy, row.PausedWhy).ShouldBe(((DateTimeOffset?)null, (string?)null, (string?)null));

        await Stop(held);
    }

    [Fact]
    public async Task ACancelledPausedJobHasNoPauseLeftAndItsCardCloses()
    {
        var held = StartOne();
        Pause(held);
        Look(held, TimeSpan.FromHours(13));
        Cards(held.State).ShouldHaveSingleItem();

        await Cancel(held);
        held.Jobs.Dispatch(JobRunner.LookAgain.Instance);

        var row = Row(held);
        row.State.ShouldBe(JobState.Cancelled);
        (row.PausedAt, row.PausedBy, row.PausedWhy).ShouldBe(((DateTimeOffset?)null, (string?)null, (string?)null));
        Cards(held.State, openOnly: false).ShouldHaveSingleItem().Outcome.ShouldBe("the job ended");

        await held.Jobs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task APauseOfTwelveHoursRaisesOneCardNamingWhoAndWhyOfferingResumeAndCancel()
    {
        var held = StartOne();
        Pause(held);

        Look(held, TimeSpan.FromHours(12) - TimeSpan.FromMinutes(1));
        Cards(held.State).ShouldBeEmpty();
        Look(held, TimeSpan.FromMinutes(1));
        Look(held, TimeSpan.FromHours(1));

        var card = Cards(held.State, openOnly: false).ShouldHaveSingleItem();
        (card.Kind, card.Bin, card.Subject).ShouldBe(("job-paused", CardBin.ForYou, Verbs.JobTarget(held.Id)));
        card.Title.ShouldContain($"job {held.Id} has been paused since");
        card.Detail.ShouldNotBeNull().ShouldContain($"by se1-tia1-parser: {Why}");
        card.Choices.Select(c => (c.Verb, c.Target)).ShouldBe([(Verbs.ResumeJob, Verbs.JobTarget(held.Id)), (Verbs.CancelJob, Verbs.JobTarget(held.Id))]);

        await Stop(held);
    }

    [Fact]
    public async Task AClosedCardIsNotRaisedAgainByALookOrARestartedNodeAndALaterPauseHasItsOwn()
    {
        var held = StartOne();
        Pause(held);
        Look(held, TimeSpan.FromHours(13));
        held.State.CloseCardsAbout(Verbs.JobTarget(held.Id), "closed by hand", JobRunner.PausedKind);

        // Days later, past every hold on a closed card.
        Look(held, TimeSpan.FromDays(5));
        var restarted = new NodeState(held.Journal, held.Clock);
        Runner(restarted, held.Clock, new FakeJobLauncher(held.Clock), new JobTreeTests.FakeTable()).Dispatch(JobRunner.LookAgain.Instance);

        Cards(held.State).ShouldBeEmpty();
        Cards(restarted).ShouldBeEmpty();

        Resume(held).Ok.ShouldBeTrue();
        Pause(held);
        Look(held, TimeSpan.FromHours(13));
        Cards(held.State).ShouldHaveSingleItem();

        await Stop(held);
    }

    [Fact]
    public async Task ResumingClosesTheCardWithItsOutcome()
    {
        var held = StartOne();
        Pause(held);
        Look(held, TimeSpan.FromHours(13));

        Resume(held).Ok.ShouldBeTrue();

        Cards(held.State, openOnly: false).ShouldHaveSingleItem().Outcome.ShouldBe("the job was resumed");

        await Stop(held);
    }

    [Fact]
    public async Task APauseOverANightResumedInTheMorningRaisesNone()
    {
        var held = StartOne();
        Pause(held);
        Look(held, TimeSpan.FromHours(11));
        Resume(held).Ok.ShouldBeTrue();
        Look(held, TimeSpan.FromHours(3));

        Cards(held.State, openOnly: false).ShouldBeEmpty();

        await Stop(held);
    }

    private static readonly DateTimeOffset PausedAt = new(2026, 12, 17, 9, 3, 0, TimeSpan.Zero);

    private static JobRow PausedRow(string? why) => new()
    {
        Id = "j13683",
        Command = "python -I night.py",
        Cwd = "/r",
        State = JobState.Running,
        LogPath = "/data/jobs/j13683.log",
        Timeout = TimeSpan.FromHours(72),
        StartedAt = PausedAt.AddHours(-1),
        PausedAt = PausedAt,
        PausedBy = "se1-night",
        PausedWhy = why,
    };

    [Fact]
    public void ThePausedLineOfAnotherDayCarriesItsDateWhoAndWhy()
    {
        var later = PausedAt.AddDays(2);

        PilotCommand.JobLine(PausedRow(Why), now: later, zone: TimeZoneInfo.Utc).ShouldContain($"paused since Thu 17 Dec 09:03 by se1-night: {Why}  python -I night.py");
        PilotCommand.JobLine(PausedRow(null), now: later, zone: TimeZoneInfo.Utc).ShouldContain("paused since Thu 17 Dec 09:03 by se1-night  python -I night.py");
        PilotCommand.JobLine(PausedRow(null), now: PausedAt.AddHours(2), zone: TimeZoneInfo.Utc).ShouldContain("paused since 09:03 by se1-night");
    }

    [Fact]
    public void ALongReasonIsCutInTheListAndWholeForTheOneJob()
    {
        var why = string.Join(' ', Enumerable.Repeat("waiting", 60)) + " the-end";

        PilotCommand.JobLine(PausedRow(why), now: PausedAt, zone: TimeZoneInfo.Utc).ShouldContain("characters, cut");
        PilotCommand.JobLine(PausedRow(why), now: PausedAt, zone: TimeZoneInfo.Utc, whole: true).ShouldContain(why);
    }

    [Fact]
    public void TheOtherClockTimesOfAJobSayTheirDayToo()
    {
        var later = PausedAt.AddDays(2);
        var kept = new KeptJob { WokeLine = "done: 3", WokeAt = PausedAt, StopAskedBy = "owner", StopAskedAt = PausedAt };
        var reading = new JobProgress { MovedAt = PausedAt };

        PilotCommand.WokeWords(kept, later, TimeZoneInfo.Utc).ShouldBe("; last woken at Thu 17 Dec 09:03 for \"done: 3\"");
        PilotCommand.StopAskedWords(kept, later, TimeZoneInfo.Utc).ShouldContain("stop asked by owner at Thu 17 Dec 09:03:");
        PilotCommand.ProgressLine(reading, "3 frames", later, TimeZoneInfo.Utc).ShouldContain("last moved Thu 17 Dec 09:03");
    }
}
