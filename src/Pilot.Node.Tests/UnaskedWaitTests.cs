using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1749: a queued start the sweep stops asking admission about because another hold (the 5-hour window's start gate) took over carries that
/// hold's reason as its Queued, never admission's old words; QueuedAt is refreshed, QueuedSince kept and no AdmittedAt stamped. Once the hold
/// lifts the next ask writes admission's answer again.
/// </summary>
public sealed class UnaskedWaitTests : ReviewTestsBase
{
    private const long Gb = 1024L * 1024 * 1024;
    private const string Memory = "waiting for memory";
    private long _free = Gb;
    private readonly RoleModels _models;

    public UnaskedWaitTests()
    {
        var settings = NodeSettings.With(NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull(), "week-pace", ["5"]).Settings.ShouldNotBeNull();
        var models = _models = new RoleModels(settings);
        _legs.Models = models;
        _legs.Slots = new AdmissionGate(_state, () => models, "DE1", _clock) { FreeMemory = () => _free };
        // The memory gate holds back only while a session of the node's runs.
        _state.PutSession(new SessionRow
        {
            Id = "other001", SessionId = "other001-0000-4000-8000-000000000000", Name = "du1-other-worker", Kind = SessionKind.Background, Cwd = "/elsewhere",
            Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
    }

    private void Window(double used) =>
        _state.PutUsage(new UsageRow
        {
            ReadAt = _clock.GetUtcNow(),
            FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = _clock.GetUtcNow() + TimeSpan.FromHours(2) },
        }, authoritative: true);

    [Fact]
    public async Task APlannerQueuedForMemoryThenHeldByTheStartGateCarriesTheGatesWordsAndTheHoldLiftingAsksAdmissionAgain()
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "tests", "1", "Work")).Ok.ShouldBeTrue();
        (await Run(Verbs.PlanFlight, "flight/TIA1", "tests")).Ok.ShouldBeTrue();
        var asked = F("TIA1");
        asked.Queued.ShouldNotBeNull().ShouldStartWith(Memory);

        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(99);
        await _legs.AdvanceAllAsync(Ct);

        var held = F("TIA1");
        held.Queued.ShouldNotBeNull().ShouldStartWith("held until ");
        held.Queued.ShouldNotContain(Memory);
        held.QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(asked.QueuedAt.ShouldNotBeNull());
        held.QueuedSince.ShouldBe(asked.QueuedSince);
        held.QueuedBehind.ShouldBeNull();
        held.AdmittedAt.ShouldBeNull();

        // The hold lifts: admission is asked again and writes its own answer.
        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(10);
        await _legs.AdvanceAllAsync(Ct);

        var again = F("TIA1");
        again.Queued.ShouldNotBeNull().ShouldStartWith(Memory);
        again.QueuedSince.ShouldBe(asked.QueuedSince);
        again.AdmittedAt.ShouldBeNull();

        // And once memory is there the wait clears and is stamped as before.
        _free = Gb * 4;
        await _legs.AdvanceAllAsync(Ct);
        F("TIA1").Queued.ShouldBeNull();
    }

    [Fact]
    public async Task ALegStartQueuedForMemoryThenHeldByTheStartGateCarriesTheGatesWordsOnTheLeg()
    {
        var flight = await NewFlight("1", "parser");
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, "parser"), "tests")).Ok.ShouldBeTrue();
        LegRow Leg() => _state.Legs(flight.Code).Single(l => l.Name == "parser");
        Leg().Queued.ShouldNotBeNull().ShouldStartWith(Memory);
        var first = Leg().QueuedAt.ShouldNotBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(99);
        await _legs.AdvanceAllAsync(Ct);

        Leg().Queued.ShouldNotBeNull().ShouldStartWith("held until ");
        Leg().QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(first);
        F(flight.Code).AdmittedAt.ShouldBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(10);
        await _legs.AdvanceAllAsync(Ct);
        Leg().Queued.ShouldNotBeNull().ShouldStartWith(Memory);
    }

    [Fact]
    public async Task ALegStartQueuedForMemoryThenPausedForGitHubsRateLimitCarriesThePausesWordsOnTheLeg()
    {
        var flight = await NewFlight("1", "parser");
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, "parser"), "tests")).Ok.ShouldBeTrue();
        LegRow Leg() => _state.Legs(flight.Code).Single(l => l.Name == "parser");
        Leg().Queued.ShouldNotBeNull().ShouldStartWith(Memory);
        var first = Leg().QueuedAt.ShouldNotBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        _legs.SetGitHubPause(flight.Code, _clock.GetUtcNow() + TimeSpan.FromHours(1));
        await _legs.AdvanceAllAsync(Ct);

        Leg().Queued.ShouldNotBeNull().ShouldStartWith("waiting for GitHub's rate limit until ");
        Leg().QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(first);
        F(flight.Code).AdmittedAt.ShouldBeNull();

        // The pause lifts: admission is asked again.
        _legs.SetGitHubPause(flight.Code, null);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _legs.AdvanceAllAsync(Ct);
        Leg().Queued.ShouldNotBeNull().ShouldStartWith(Memory);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewerStartQueuedForMemoryThenHeldByTheStartGateCarriesTheGatesWordsOnTheFlight()
    {
        _free = Gb * 4;
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        _free = Gb;
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "tests")).Error.ShouldBeNull();
        var asked = F(flight.Code);
        asked.Queued.ShouldNotBeNull().ShouldStartWith(Memory);

        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(99);
        await _legs.AdvanceAllAsync(Ct);

        var held = F(flight.Code);
        held.Queued.ShouldNotBeNull().ShouldStartWith("held until ");
        held.QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(asked.QueuedAt.ShouldNotBeNull());
        held.QueuedSince.ShouldBe(asked.QueuedSince);
        held.AdmittedAt.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewerStartTheStartGateHoldsWithNothingQueuedCarriesTheGatesWordsSoAdmissionStillRanksIt()
    {
        // SE1, 2026-12-15: the 5-hour window held PIL193's re-review at 08:04 (card PIL193c17) with nothing queued on it. The review was let go
        // (Review null) and no wait written, so admission read the flight as wanting nothing; when the hold lifted at 08:27 PIL229's queued leg
        // took the repo, and PIL193's review, the step #1521 lets go first, asked 26 s later and waited behind it.
        _free = Gb * 4;
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        await Started(_legs, flight.Code);
        F(flight.Code).Queued.ShouldBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(99);
        (await Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "tests")).Error.ShouldBeNull();

        var held = F(flight.Code);
        held.Review.ShouldBeNull();
        held.Queued.ShouldNotBeNull().ShouldStartWith("held until ");
        held.QueuedSince.ShouldNotBeNull();
        // Ready, and its only step left its review: ranked against the repo's queued starts, ahead of a leg (#1521), not left out of them.
        var legs = _state.Legs(flight.Code);
        AdmissionPhases.Of(held, [], legs, [], asking: false).ShouldBe(AdmissionPhase.Ready);
        AdmissionPhases.ReviewNext(held, legs).ShouldBeTrue();

        // The hold lifts: the sweep starts the reviewer, and the wait clears.
        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(10);
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);
        var reviewing = F(flight.Code);
        reviewing.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        reviewing.Queued.ShouldBeNull();
    }

    /// <summary>A flight whose legs are done and PR open, its review let go (Review null) and nothing queued on it: what the sweeps meet when a hold took the review.</summary>
    private async Task<FlightRow> FlightWithItsReviewDue(string number = "1")
    {
        _free = Gb * 4;
        var flight = await NewFlight(number, "parser");
        await Fly(flight, "parser");
        await Started(_legs, flight.Code);
        _state.UpdateFlight(flight.Code, f => f with { Review = null, Queued = null, QueuedAt = null, QueuedSince = null });
        return flight;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheSweepAloneWritesTheStartGatesWordsOnAReviewDueWithNothingQueued()
    {
        // Advance.cs's sweep (not StartReviewAsync) finds the review due under a spent window and must write the wait itself (review: true).
        var flight = await FlightWithItsReviewDue();
        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(99);
        await _legs.AdvanceAllAsync(Ct);

        var held = F(flight.Code);
        held.Review.ShouldBeNull();
        held.Queued.ShouldNotBeNull().ShouldStartWith("held until ");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheSweepAloneWritesGitHubsRateLimitWordsOnAReviewDueWithNothingQueued()
    {
        var flight = await FlightWithItsReviewDue();
        _clock.Advance(TimeSpan.FromMinutes(1));
        _legs.SetGitHubPause(flight.Code, _clock.GetUtcNow() + TimeSpan.FromHours(1));
        await _legs.AdvanceAllAsync(Ct);

        var held = F(flight.Code);
        held.Review.ShouldBeNull();
        held.Queued.ShouldNotBeNull().ShouldStartWith("waiting for GitHub's rate limit until ");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewHeldByTheStartGateStillGoesBeforeAnotherFlightsQueuedLegWhenTheHoldLiftsOnOneFlightPerRepo()
    {
        // SE1, 2026-12-15: the hold lifted and another flight's queued leg took the repo before the held review (#1521 puts a review first).
        _models.Apply(NodeSettings.With(NodeSettings.With(NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull(), "week-pace", ["5"]).Settings.ShouldNotBeNull(), "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        // The leg's flight is created first, so it is the older: age alone would put its leg ahead, and only ReviewNext can put the review first.
        var other = await NewFlight("1", "other");
        var reviewing = await FlightWithItsReviewDue("2");
        _free = Gb;
        (await Run(Verbs.StartLeg, Verbs.LegTarget(other.Code, "other"), "tests")).Ok.ShouldBeTrue();
        _state.Legs(other.Code).Single(l => l.Name == "other").Queued.ShouldNotBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(99);
        await _legs.AdvanceAllAsync(Ct);
        F(reviewing.Code).Queued.ShouldNotBeNull().ShouldStartWith("held until ");

        _clock.Advance(TimeSpan.FromMinutes(1));
        Window(10);
        _free = Gb * 4;
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, reviewing.Code);

        F(reviewing.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        _state.Legs(other.Code).Single(l => l.Name == "other").State.ShouldNotBe(LegState.Flying);
    }

    [Fact]
    public async Task AWeekSpentAtItsLimitHoldsAPlannerQueuedForMemoryWithTheWeeksWordsAndLiftingAsksAdmissionAgain()
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "tests", "1", "Work")).Ok.ShouldBeTrue();
        (await Run(Verbs.PlanFlight, "flight/TIA1", "tests")).Ok.ShouldBeTrue();
        var asked = F("TIA1");
        asked.Queued.ShouldNotBeNull().ShouldStartWith(Memory);

        _clock.Advance(TimeSpan.FromMinutes(1));
        _state.PutUsage(new UsageRow
        {
            ReadAt = _clock.GetUtcNow(),
            FiveHour = new UsageWindow { UsedPercent = 10, ResetsAt = _clock.GetUtcNow() + TimeSpan.FromHours(2) },
            SevenDay = new UsageWindow { UsedPercent = 80, ResetsAt = _clock.GetUtcNow() + TimeSpan.FromDays(3) },
        }, authoritative: true);
        await _legs.AdvanceAllAsync(Ct);

        var held = F("TIA1");
        held.Queued.ShouldNotBeNull().ShouldContain("7-day window");
        held.Queued.ShouldNotContain(Memory);
        held.QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(asked.QueuedAt.ShouldNotBeNull());
        held.AdmittedAt.ShouldBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        _state.PutUsage(new UsageRow
        {
            ReadAt = _clock.GetUtcNow(),
            FiveHour = new UsageWindow { UsedPercent = 10, ResetsAt = _clock.GetUtcNow() + TimeSpan.FromHours(2) },
            SevenDay = new UsageWindow { UsedPercent = 10, ResetsAt = _clock.GetUtcNow() + TimeSpan.FromDays(3) },
        }, authoritative: true);
        await _legs.AdvanceAllAsync(Ct);
        F("TIA1").Queued.ShouldNotBeNull().ShouldStartWith(Memory);
    }

    [Fact]
    public async Task AConnectedFlightsWaitIsStampedNowAndNeverKeepsAnOlderAdmissionTime()
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "tests", "1", "Work")).Ok.ShouldBeTrue();
        (await Run(Verbs.PlanFlight, "flight/TIA1", "tests")).Ok.ShouldBeTrue();
        var asked = F("TIA1");
        asked.QueuedAt.ShouldNotBeNull();
        _state.UpdateFlight("TIA1", f => f with { State = FlightState.Held });
        _clock.Advance(TimeSpan.FromMinutes(10));
        (await Run(Verbs.PlanFlight, "flight/TIA1", "tests")).Ok.ShouldBeTrue();

        var waiting = F("TIA1");
        waiting.Queued.ShouldNotBeNull().ShouldNotContain(Memory);
        waiting.QueuedAt.ShouldNotBeNull().ShouldBeGreaterThan(asked.QueuedAt.ShouldNotBeNull().AddMinutes(9));
        waiting.QueuedBehind.ShouldBeNull();
    }
}
