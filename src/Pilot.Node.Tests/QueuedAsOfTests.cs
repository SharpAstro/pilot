using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1749: a queued reason says when the node last asked admission (QueuedAt): stamped on every ask that still waits, written when the words
/// change or the stamp is 5 minutes old, cleared with the wait, and shown as '(as of HH:mm)' or '(as of HH:mm, not asked since)'.
/// </summary>
public sealed class QueuedAsOfTests : LegCommanderTestsBase
{
    private const long Gb = 1024L * 1024 * 1024;
    private long _free = Gb;

    public QueuedAsOfTests()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        var models = new RoleModels(settings);
        _legs.Models = models;
        _legs.Slots = new AdmissionGate(_state, () => models, "DE1", _clock) { FreeMemory = () => _free };
        // The memory gate holds back only while a session of the node's runs.
        _state.PutSession(new SessionRow
        {
            Id = "other001", SessionId = "other001-0000-4000-8000-000000000000", Name = "du1-other-worker", Kind = SessionKind.Background, Cwd = "/elsewhere",
            Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
    }

    private async Task PlanQueued()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeTrue();
    }

    private FlightRow Row() => _state.Flights().Single();

    [Fact]
    public async Task APlannerUnderTheFloorWritesTheAvailableWordsAndTheTimeOfTheAsk()
    {
        await PlanQueued();

        var row = Row();
        row.Queued.ShouldBe("waiting for memory: 1.0 GB available, 1.5 GB needed to start a session");
        row.QueuedAt.ShouldNotBeNull().ShouldBe(_clock.GetUtcNow(), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ADifferentFigureOnTheNextSweepRewritesTheWordsAndTheTime()
    {
        await PlanQueued();
        var first = Row().QueuedAt.ShouldNotBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        _free = Gb / 2;
        await _legs.AdvanceAllAsync(Ct);

        Row().Queued.ShouldBe("waiting for memory: 0.5 GB available, 1.5 GB needed to start a session");
        Row().QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(first);
    }

    [Fact]
    public async Task TheSameFigureWithinFiveMinutesWritesNoRowAndPastFiveMinutesRestamps()
    {
        await PlanQueued();
        var first = Row().QueuedAt.ShouldNotBeNull();

        _clock.Advance(TimeSpan.FromMinutes(4));
        await _legs.AdvanceAllAsync(Ct);
        Row().QueuedAt.ShouldBe(first);

        _clock.Advance(TimeSpan.FromMinutes(2));
        await _legs.AdvanceAllAsync(Ct);
        Row().QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(first);
        Row().QueuedSince.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(first);
    }

    [Fact]
    public async Task AnAdmittedStartClearsTheQueuedReasonAndItsTime()
    {
        await PlanQueued();
        Row().QueuedAt.ShouldNotBeNull();

        _free = Gb * 4;
        await _legs.AdvanceAllAsync(Ct);

        Row().Queued.ShouldBeNull();
        Row().QueuedAt.ShouldBeNull();
    }

    [Fact]
    public void TheHelperShowsTheTimeTheDateWhenNotTodayAndNotAskedSinceOnceItIsOlderThanTwiceTheRefresh()
    {
        var at = new DateTimeOffset(2026, 12, 9, 8, 43, 0, TimeSpan.Zero);
        FlightPhases.WithAsOf("why", at, TimeZoneInfo.Utc, at.AddMinutes(1)).ShouldBe("why (as of 08:43)");
        FlightPhases.WithAsOf("why", at, TimeZoneInfo.Utc, at.AddMinutes(10)).ShouldBe("why (as of 08:43)");
        FlightPhases.WithAsOf("why", at, TimeZoneInfo.Utc, at.AddMinutes(10).AddSeconds(1)).ShouldBe("why (as of 08:43, not asked since)");
        FlightPhases.WithAsOf("why", at, TimeZoneInfo.Utc, at.AddDays(1)).ShouldBe("why (as of 2026-12-09 08:43, not asked since)");
        FlightPhases.WithAsOf("why", null, TimeZoneInfo.Utc, at).ShouldBe("why");
    }
}
