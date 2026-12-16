using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The Opus cap on the starts that review and fix: a flight's reviewer, a PR review and a PR fixer each wait with their why
/// (a Handled line or the flight's queued state, never a ring or a stall) and start by themselves on the sweep once a slot frees.
/// </summary>
internal static class AdmissionHeld
{
    public static RoleModels CapOfOne()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["1"]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "worker-range", ["opus"]).Settings.ShouldNotBeNull();
        settings = NodeSettings.With(settings, "reviewer-range", ["opus"]).Settings.ShouldNotBeNull();
        return new RoleModels(settings);
    }

    public static SessionRow Opus(string name, SessionState state = SessionState.Working) => new()
    {
        Id = name[^8..], SessionId = name[^8..] + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "/elsewhere",
        Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    };
}

public sealed class AdmissionFlightReviewTests : ReviewTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightReviewAtTheOpusCapWaitsWithItsWhyOnTheFlightRingsNothingAndStartsOnTheSweepOnceTheSlotFrees()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        _legs.Models = AdmissionHeld.CapOfOne();
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker"));
        var workers = _workers.Started.Count;

        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();

        _workers.Started.Count.ShouldBe(workers);
        var waiting = F(flight.Code);
        waiting.Review.ShouldBeNull();
        waiting.Queued.ShouldNotBeNull().ShouldStartWith("waiting for an Opus slot");
        Open().Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();
        Open().Where(c => c.Kind == LegWatch.ReviewStalled).ShouldBeEmpty();

        // The other session ends: the sweep starts the reviewer, with no one asking again.
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker", SessionState.Ended));
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        _workers.Started.Last().Name.ShouldBe(Reviewer(flight.Code));
        var flying = F(flight.Code);
        flying.Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        flying.Queued.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightWhoseOnlyStepLeftIsItsReviewGoesBeforeAnOlderFlightsNextLegAndAYoungerPlanner()
    {
        // PIL1521 (PIL1480 #1517: its review waited 2 h 30 min behind PIL1486's leg starts). TIA1 is older and has two legs, the first flying;
        // TIA2 is younger, its legs are done and its PR open, its review queued behind TIA1.
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        var older = await NewFlight("1", "one");
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(older.Code), "controller", "name=two", "goal=Then this", "done-when=It is done", "item=The step")).Ok.ShouldBeTrue();
        var younger = await NewFlight("2", "parser");
        await Fly(younger, "parser");
        // The last leg's end started TIA2's reviewer by itself: its review is taken back, so the repo is free for TIA1's leg and the review is asked afresh below.
        await Started(_legs, younger.Code);
        _state.UpdateFlight(younger.Code, f => f with { Review = null });
        (await Run(Verbs.StartLeg, Verbs.LegTarget(older.Code, "one"), "controller")).Error.ShouldBeNull();
        await Started(_legs, older.Code);
        var first = _state.Legs(older.Code).Single(l => l.Name == "one");
        first.State.ShouldBe(LegState.Flying, $"queued: {first.Queued}");
        // A flight holds its repo only while a step of it runs (#1521): TIA1's flying leg is one, through its worker's listed row.
        _state.PutSession(new SessionRow
        {
            Id = "aaaa0001", SessionId = "aaaa0001-0000-4000-8000-000000000000", Name = "du1-tia1-one", Kind = SessionKind.Background, Cwd = "/r", Role = SessionRole.Worker,
            Flight = "TIA1", Leg = "one", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(younger.Code), "controller")).Error.ShouldBeNull();
        F(younger.Code).Review.ShouldBeNull();
        F(younger.Code).Queued.ShouldNotBeNull().ShouldContain("TIA1 holds it");

        // TIA1's first leg ends: its next start is ranked against TIA2's queued review, and the review goes first.
        _state.PutLeg(_state.Legs(older.Code).Single(l => l.Name == "one") with { State = LegState.Done, FinishedAt = DateTimeOffset.UtcNow });
        (await Run(Verbs.StartLeg, Verbs.LegTarget(older.Code, "two"), "controller", "anyway")).Error.ShouldBeNull();
        _state.Legs(older.Code).Single(l => l.Name == "two").Queued.ShouldNotBeNull().ShouldContain("TIA2 goes first (only its review is left)");

        // A third, younger flight's planner does not pass it either.
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", "3", "Flight 3")).Ok.ShouldBeTrue();
        (await Run(Verbs.PlanFlight, "flight/TIA3", "controller")).Error.ShouldBeNull();
        F("TIA3").Queued.ShouldNotBeNull().ShouldContain("TIA2 goes first (only its review is left)");

        // The sweep starts TIA2's reviewer first, and the two others keep waiting (the reviewer holds the repo now).
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, younger.Code);
        F(younger.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        _workers.Started.Select(w => w.Name).ShouldContain(Reviewer(younger.Code));
        _workers.Started.Select(w => w.Name).ShouldNotContain("du1-tia1-two");
        _workers.Started.Select(w => w.Name).ShouldNotContain("du1-tia3-plan");
        Open().Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();
    }

    private const string Findings = "## Blocking\n- the parser drops a token";

    /// <summary>
    /// One flight per repo: TIA1's PR is open and its reviewer working; TIA2's leg flies (recorded Flying, so TIA2 holds the repo once
    /// TIA1's review is over). TIA1's review then says changes, and the findings round it sends waits for the repo (#1521).
    /// </summary>
    private async Task<FlightRow> FindingsRoundHeldByTia2()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        await NewFlight("2", "other");
        _state.PutLeg(Other() with { State = LegState.Flying, Worker = "du1-tia2-other", StartedAt = DateTimeOffset.UtcNow });

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", Findings)).Error.ShouldBeNull();
        return flight;
    }

    private LegRow Parser() => _state.Legs("TIA1").Single(l => l.Name == "parser");

    private LegRow Other() => _state.Legs("TIA2").Single(l => l.Name == "other");

    [Fact]
    public async Task AFindingsRoundAdmissionHoldsSaysItWaitsNotThatItStartedAndStartsOnTheSweepOnceTheRepoFrees()
    {
        // The review of #1554 (R2): the held round raised the "started a fix round" line and no card, while nothing had started.
        var flight = await FindingsRoundHeldByTia2();

        Parser().State.ShouldBe(LegState.Done);
        Parser().GoArounds.ShouldBe(0);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NodeFixRoundKind);
        var waiting = _state.Cards().Single(c => c.Kind == LegCommander.NodeFixRoundWaitingKind);
        waiting.Bin.ShouldBe(CardBin.Handled);
        waiting.Title.ShouldContain("waits for the repo");
        waiting.Detail.ShouldNotBeNull().ShouldContain("TIA2 holds it");
        waiting.Detail.ShouldContain("the parser drops a token");
        F(flight.Code).Queued.ShouldNotBeNull().ShouldContain("TIA2 holds it");

        // Still held: the sweep asks again, starts nothing and says nothing more.
        await _legs.AdvanceAllAsync(Ct);
        Parser().State.ShouldBe(LegState.Done);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NodeFixRoundKind);

        // TIA2's leg is no longer flying: the sweep sends the round, and says it started then.
        // Its PR open, so the round takes the merge back off the lock: the flight, which the admission's end wrote, is read as it is then.
        _state.PutLeg(Other() with { State = LegState.Planned, Worker = null, StartedAt = null });
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        Parser().State.ShouldBe(LegState.Flying);
        Parser().GoArounds.ShouldBe(1);
        Parser().ReviewGoArounds.ShouldBe(1);
        Parser().GoAroundReasons.ShouldHaveSingleItem().By.ShouldBe(LegWatch.Who);
        F(flight.Code).Queued.ShouldBeNull();
        var started = _state.Cards().Single(c => c.Kind == LegCommander.NodeFixRoundKind);
        started.Bin.ShouldBe(CardBin.Handled);
        started.Detail.ShouldNotBeNull().ShouldContain($"round 1 of at most {LegCommander.MaxReviewGoArounds}");
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
    }

    [Fact]
    public async Task AWaitingFindingsRoundThatTheSweepsSendIsRefusedClearsItsWaitAndRaisesTheFindingsCard()
    {
        var flight = await FindingsRoundHeldByTia2();
        // Meanwhile the leg reached its review go-around cap: the node's own send is refused there.
        _state.PutLeg(Parser() with { ReviewGoArounds = LegCommander.MaxReviewGoArounds });
        _state.PutLeg(Other() with { State = LegState.Planned, Worker = null, StartedAt = null });

        await _legs.AdvanceAllAsync(Ct);

        Parser().State.ShouldBe(LegState.Done);
        F(flight.Code).Queued.ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NodeFixRoundKind);
        var card = Open().Single(c => c.Kind == LegCommander.ReviewChanges);
        card.Detail.ShouldNotBeNull().ShouldContain("the parser drops a token");

        // Said once: the next sweep has nothing waiting and raises nothing more.
        await _legs.AdvanceAllAsync(Ct);
        _state.Cards().Count(c => c.Kind == LegCommander.ReviewChanges).ShouldBe(1);
    }

    [Fact]
    public async Task AFindingsRoundsWaitLeftByARestartedNodeIsClearedAndItsCardRaised()
    {
        var flight = await FindingsRoundHeldByTia2();
        F(flight.Code).Queued.ShouldNotBeNull();

        // A node restarted: the same store, a commander that holds no waiting go-around.
        var options = new NodeOptions(Path.Combine(_root, "node2.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        var restarted = new LegCommander(_state, _workers, new FakeChecks(), _github, _git, new Planes(_git), _flights, options, _clock)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
            Models = _legs.Models,
        };
        await restarted.AdvanceAllAsync(Ct);

        F(flight.Code).Queued.ShouldBeNull();
        Parser().State.ShouldBe(LegState.Done);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.NodeFixRoundKind);
        Open().Single(c => c.Kind == LegCommander.ReviewChanges).Detail.ShouldNotBeNull().ShouldContain("the parser drops a token");
    }
}

public sealed class AdmissionPrReviewTests : PrReviewTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrReviewAtTheOpusCapAnswersQueuedLeavesOneHandledCardAndStartsOnTheSweepAndSaysItOnce()
    {
        _reviews.Models = AdmissionHeld.CapOfOne();
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker"));

        var answer = await Run(Verbs.ReviewPr, "pr/acme/widget#7", "controller");

        answer.Error.ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
        var card = _state.Cards().Where(c => c.Kind == PrReviews.WaitingKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Handled);

        // Still full: asked again by the sweep, said once, nothing started.
        await _reviews.SweepAsync(Ct);
        _workers.Started.ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == PrReviews.WaitingKind).ShouldBe(1);
        _state.Cards(openOnly: true).Where(c => c.Bin == CardBin.Ring).ShouldBeEmpty();

        _state.PutSession(AdmissionHeld.Opus("du1-other-worker", SessionState.Ended));
        await _reviews.SweepAsync(Ct);

        _workers.Started.ShouldHaveSingleItem();
        Row("acme/widget", 7).State.ShouldBe(PrReviewState.Reviewing);
        _state.Cards().Count(c => c.Kind == PrReviews.WaitingKind).ShouldBe(1, "admitted: no second line");
    }
}

[Trait("Category", "Slow")]
public sealed class AdmissionPrFixTests : PrFixTestsBase
{
    [Fact]
    public async Task APrFixerAtTheOpusCapWaitsWithAHandledCardAndStartsOnTheSweepAndSaysItOnce()
    {
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        var row = Row;
        _reviews.Models = AdmissionHeld.CapOfOne();
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker"));
        (await Run(Verbs.PrVerdict, "acme/widget#7", row.Reviewer, "changes", "Two things are wrong.", "README.md:1 no")).Error.ShouldBeNull();

        // A review the node posted goes on to its fixer after the post, not within the verdict's answer.
        for (var i = 0; i < 500 && !_state.Cards().Any(c => c.Kind == PrReviews.WaitingKind); i++)
        {
            await Task.Delay(10, Ct);
        }
        Fixers.ShouldBeEmpty();
        _state.Cards().Where(c => c.Kind == PrReviews.WaitingKind).ShouldHaveSingleItem().Bin.ShouldBe(CardBin.Handled);

        _state.PutSession(AdmissionHeld.Opus("du1-other-worker", SessionState.Ended));
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
        _state.Cards().Count(c => c.Kind == PrReviews.WaitingKind).ShouldBe(1, "admitted: no second line");
    }
}
