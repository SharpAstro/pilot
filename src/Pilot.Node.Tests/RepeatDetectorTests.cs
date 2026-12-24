using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL1285: a card kind on the same subject twice, or one failure signature twice on a flight, is one find-the-cause task.</summary>
public sealed class RepeatDetectorTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FailureLedger _failures = new();
    private readonly RepeatDetector _detector;

    public RepeatDetectorTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _detector = new RepeatDetector(_state, _failures, _time);
    }

    private static FailureRecord Failure(string signature, DateTimeOffset at, string head) =>
        new("pilot", 12, "PIL1", head, FailureWhere.Ci, 0, "Some.Test", "expected 1 but was 2", signature, "", 0, at);

    private CardRow Repeats() => _state.Cards().Single(c => c.Kind == CardKinds.RepeatTask);

    [Theory]
    [InlineData("digest", "flight/PIL1")]
    [InlineData("usage-week", "node")]
    [InlineData("model-cap", "node")]
    [InlineData("session-waiting", "session/s1")]
    public void TwoCardsOfARoutineKindOnOneSubjectRaiseNoTask(string kind, string subject)
    {
        var first = _state.RaiseCard(CardBin.Ring, kind, subject, "first");
        _state.CloseCard(first.Id, "pressed", "owner");
        _time.Advance(TimeSpan.FromHours(2));
        _state.RaiseCard(CardBin.Ring, kind, subject, "second");

        _state.Cards().Count(c => c.Kind == kind).ShouldBe(2);
        _detector.Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }

    [Fact]
    public void ThePrReadyLifecycleOfOneFlightRaisesNoTask()
    {
        var first = _state.RaiseCard(CardBin.Ring, LegCommander.PrReady, "flight/PIL1", "PIL1: checks running");
        _state.CloseCard(first.Id, "pressed", "owner");
        _time.Advance(TimeSpan.FromMinutes(20));
        _state.RaiseCard(CardBin.Ring, LegCommander.PrReady, "flight/PIL1", "PIL1: queued, ready to merge");

        _state.Cards().Count(c => c.Kind == LegCommander.PrReady).ShouldBe(2);
        _detector.Look().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("c12854", "c12854")]
    [InlineData("PIL1410c3", "PIL1410c3")]
    [InlineData("TIA1611cc1", "TIA1611cc1")]
    [InlineData("PIL1410", null)]
    [InlineData("cx1", null)]
    [InlineData("flight failed", null)]
    public void TheSecondCardOfAPairIsReadInEitherShapeAndNothingElseIsACard(string second, string? expected)
    {
        var task = CardSeeds.Card("c9", DateTimeOffset.UnixEpoch, detail: $"Twice. [pair: c1 + {second}]");
        RepeatDetector.SecondCardOf(task).ShouldBe(expected);
    }

    [Fact]
    [Trait("Category", InvariantTraitTests.Invariant)]
    public void EveryRingAndForYouKindIsClassedOnce()
    {
        // #1411: the kinds a Ring or For-you card can have, by the card catalog; a kind raised only as Handled is never counted, so needs no class.
        var counted = CardKindCatalog.All.Where(e => e.Bins.Split('|').Any(b => b is "Ring" or "ForYou")).Select(e => e.Kind).ToHashSet(StringComparer.Ordinal);

        counted.Where(k => !RepeatDetector.FaultKinds.Contains(k) && !RepeatDetector.RecurringKinds.Contains(k)).Order().ShouldBeEmpty(
            "class each kind in RepeatDetector: FaultKinds (two on one subject make a find-the-cause task) or RecurringKinds (it comes back by design)");
        RepeatDetector.FaultKinds.Intersect(RepeatDetector.RecurringKinds).ShouldBeEmpty("a kind is a fault or recurs, not both");
        RepeatDetector.FaultKinds.Concat(RepeatDetector.RecurringKinds).Where(k => !counted.Contains(k)).Order().ShouldBeEmpty(
            "a classed kind no Ring or For-you card has any more (renamed, removed, or raised only as Handled now) leaves the lists");
        RepeatDetector.RecurringKinds.ShouldContain(LegCommander.PrReady);
        RepeatDetector.RecurringKinds.ShouldContain(Digest.Kind);
    }

    [Theory]
    [InlineData("watchtower")]
    [InlineData("a-kind-nobody-classed")]
    public void AKindInNeitherListNeverPairs(string kind)
    {
        _state.RaiseCard(CardBin.Ring, kind, "flight/PIL1", "first");
        _time.Advance(TimeSpan.FromHours(1));
        _state.RaiseCard(CardBin.Ring, kind, "flight/PIL1", "second");

        _detector.Look().ShouldBeEmpty();
    }

    [Fact]
    public void ALegCapCardClosedByItsLegsRemovalAndTheRenamedLegsCardRaiseNoTask()
    {
        var first = _state.RaiseCard(CardBin.ForYou, LegCommander.LegCapKind, "flight/TIA1", "A past the plan");
        _state.CloseCardsAbout("flight/TIA1", LegCommander.SupersededOutcome + "TIA1/A was removed", LegCommander.LegCapKind);
        _time.Advance(TimeSpan.FromSeconds(5));
        _state.RaiseCard(CardBin.ForYou, LegCommander.LegCapKind, "flight/TIA1", "B past the plan");

        _state.Cards().Single(c => c.Id == first.Id).State.ShouldBe(CardState.Closed);
        _detector.Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }

    [Theory]
    [InlineData(JobRunner.NothingWaitsOutcome, "dismissed", 0)]
    [InlineData("dismissed", JobRunner.NothingWaitsOutcome, 0)]
    [InlineData("dismissed", null, 1)]
    public void AJobIdlePairRaisesNoTaskWhenEitherCardClosedBecauseNothingWaited(string first, string? second, int tasks)
    {
        _state.RaiseCard(CardBin.ForYou, JobRunner.IdleKind, "job/j1", "idle for 15m");
        _state.CloseCardsAbout("job/j1", first, JobRunner.IdleKind);
        _time.Advance(TimeSpan.FromMinutes(20));
        _state.RaiseCard(CardBin.ForYou, JobRunner.IdleKind, "job/j1", "idle for 35m");
        if (second is not null)
        {
            _state.CloseCardsAbout("job/j1", second, JobRunner.IdleKind);
        }

        _state.Cards(openOnly: false).Count(c => c.Kind == JobRunner.IdleKind).ShouldBe(2);
        _detector.Look().Count.ShouldBe(tasks);
    }

    [Theory]
    [InlineData(StraySweep.StillRunningOutcome + "a live session owns it now", false)]
    [InlineData("the process is gone", true)]
    public void AStrayProcessPairRaisesATaskOnlyWhenTheFirstCardClosedGone(string outcome, bool task)
    {
        _state.RaiseCard(CardBin.Ring, StraySweep.Kind, "process:32912@1796854542", "stray");
        _state.CloseCardsAbout("process:32912@1796854542", outcome, StraySweep.Kind);
        _time.Advance(TimeSpan.FromMinutes(5));
        _state.RaiseCard(CardBin.Ring, StraySweep.Kind, "process:32912@1796854542", "stray again");

        _detector.Look().Count.ShouldBe(task ? 1 : 0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(null, true)]
    public void APrsCapCardRaisesATaskOnlyWhenItsFirstCardWasAnswered(bool? overtakenByHead, bool task)
    {
        const string Pr = "pr/acme/widget#7";
        _state.RaiseCard(CardBin.Ring, PrReviews.FixCappedKind, Pr, "capped");
        var outcome = overtakenByHead switch
        {
            true => PrReviews.OvertakenCapOutcome("the head moved past abc to def"),
            false => PrReviews.OvertakenCapOutcome("a newer review started at def"),
            null => "a fixer started",
        };
        _state.CloseCardsAbout(Pr, outcome, PrReviews.FixCappedKind);
        _time.Advance(TimeSpan.FromMinutes(5));
        _state.RaiseCard(CardBin.Ring, PrReviews.FixCappedKind, Pr, "capped again");

        _detector.Look().Count.ShouldBe(task ? 1 : 0);
    }

    [Fact]
    public void AFixFailedPairWhoseFirstCardANewerReviewClosedStillRaisesOneTask()
    {
        const string Pr = "pr/acme/widget#7";
        _state.RaiseCard(CardBin.Ring, PrReviews.FixFailedKind, Pr, "failed");
        _state.CloseCardsAbout(Pr, "a newer review started at def", PrReviews.FixFailedKind);
        _time.Advance(TimeSpan.FromMinutes(5));
        _state.RaiseCard(CardBin.Ring, PrReviews.FixFailedKind, Pr, "failed again");

        _detector.Look().Count.ShouldBe(1);
    }

    [Fact]
    public void ALegCapCardClosedByAFurtherLegsCardRaisesNoTask()
    {
        _state.RaiseCard(CardBin.ForYou, LegCommander.LegCapKind, "flight/TIA1", "A past the plan");
        _state.CloseCardsAbout("flight/TIA1", LegCommander.SupersededOutcome + "a further leg was planned", LegCommander.LegCapKind);
        _state.RaiseCard(CardBin.ForYou, LegCommander.LegCapKind, "flight/TIA1", "B past the plan");

        _detector.Look().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Remove A")]
    [InlineData("dismissed")]
    [InlineData("TIA1 landed")]
    public void ALegCapCardClosedForAnotherReasonAndAnotherStillRaisesOneTask(string outcome)
    {
        var first = _state.RaiseCard(CardBin.ForYou, LegCommander.LegCapKind, "flight/TIA1", "A past the plan");
        _state.CloseCard(first.Id, outcome, "owner");
        _time.Advance(TimeSpan.FromHours(1));
        _state.RaiseCard(CardBin.ForYou, LegCommander.LegCapKind, "flight/TIA1", "B past the plan");

        _detector.Look().ShouldHaveSingleItem();
    }

    [Fact]
    public void AFaultKindTwiceOnOneFlightStillRaisesExactlyOneTask()
    {
        var first = _state.RaiseCard(CardBin.Ring, "worker-failed", "flight/PIL1", "worker failed");
        _state.CloseCard(first.Id, "pressed", "owner");
        _time.Advance(TimeSpan.FromHours(1));
        _state.RaiseCard(CardBin.Ring, "worker-failed", "flight/PIL1", "worker failed");

        _detector.Look().ShouldHaveSingleItem();
        _state.Cards().Count(c => c.Kind == CardKinds.RepeatTask).ShouldBe(1);
    }

    [Fact]
    public void TheSecondCardOfAKindOnTheSameSubjectOpensOneHandledTaskNamingBothWithTheirEvidence()
    {
        var first = _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "PIL1's PR is red", "run 1 failed");
        _detector.Look().ShouldBeEmpty();
        _state.CloseCard(first.Id, "pressed", "owner");
        _time.Advance(TimeSpan.FromHours(2));
        var second = _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "PIL1's PR is red", "run 2 failed");

        var found = _detector.Look().ShouldHaveSingleItem();

        var task = _state.Cards().Single(c => c.Kind == CardKinds.RepeatTask);
        task.Bin.ShouldBe(CardBin.Handled);
        task.Detail.ShouldNotBeNull().ShouldContain(first.Id);
        task.Detail.ShouldNotBeNull().ShouldContain(second.Id);
        task.Detail.ShouldNotBeNull().ShouldContain("run 1 failed");
        task.Detail.ShouldNotBeNull().ShouldContain("run 2 failed");
        found.Told.ShouldContain("do not press again");
        _detector.IsSecond(second.Id).ShouldBeTrue();
        _detector.IsSecond(first.Id).ShouldBeFalse();
    }

    [Fact]
    public void ACardIsASecondOccurrenceByAnEarlierCardInItsWindowAndTheFirstIsNot()
    {
        const string Kind = "pr-checks-failed";
        _detector.IsSecondOccurrence(Kind, "flight/PIL1").ShouldBeFalse();
        var first = _state.RaiseCard(CardBin.Ring, Kind, "flight/PIL1", "red");
        _detector.IsSecondOccurrence(Kind, "flight/PIL1").ShouldBeFalse("a raise now returns the open card, which is the first");
        _state.CloseCard(first.Id, "pressed", "owner");
        _detector.IsSecondOccurrence(Kind, "flight/PIL1").ShouldBeTrue("a raise now would be the second");
        _detector.IsSecondOccurrence(Kind, "flight/PIL2").ShouldBeFalse();

        _time.Advance(TimeSpan.FromHours(23));
        var second = _state.RaiseCard(CardBin.Ring, Kind, "flight/PIL1", "red");
        _time.Advance(TimeSpan.FromHours(2));

        _detector.IsSecondOccurrence(Kind, "flight/PIL1", second).ShouldBeTrue("the window is between the two cards, not up to now");
        _detector.IsSecondOccurrence(Kind, "flight/PIL1", first).ShouldBeFalse();
    }

    [Fact]
    public void ThePairNeverOpensASecondTaskNotWhileOneIsOpenAndNotAfterItClosed()
    {
        var first = _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red");
        _state.CloseCard(first.Id, "pressed", "owner");
        _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red");
        _detector.Look().Count.ShouldBe(1);
        _detector.Look().ShouldBeEmpty();

        _state.CloseCard(Repeats().Id, "done", "node");
        _detector.Look().ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == CardKinds.RepeatTask).ShouldBe(1);
    }

    [Fact]
    public void AnEarlierOccurrenceOlderThanTheWindowIsNotACountedOne()
    {
        _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red");
        _time.Advance(TimeSpan.FromHours(25));
        _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red");

        _detector.Look().ShouldBeEmpty();
    }

    [Fact]
    public void AnotherSubjectOrAnotherKindIsNotARepeat()
    {
        _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red");
        _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL2", "red");
        _state.RaiseCard(CardBin.Ring, "leg-failed", "flight/PIL1", "failed");

        _detector.Look().ShouldBeEmpty();
    }

    [Fact]
    public void TheSameFailureSignatureTwiceOnOneFlightOpensOneTaskNamingBothFailures()
    {
        _failures.Add(Failure("test:Some.Test", Start, "aaa111"));
        _detector.Look().ShouldBeEmpty();
        _failures.Add(Failure("test:Some.Test", Start.AddHours(3), "bbb222"));
        _time.Advance(TimeSpan.FromHours(3));

        var found = _detector.Look().ShouldHaveSingleItem();

        var task = Repeats();
        task.Subject.ShouldBe("flight/PIL1");
        task.Detail.ShouldNotBeNull().ShouldContain("aaa111");
        task.Detail.ShouldNotBeNull().ShouldContain("bbb222");
        task.Detail.ShouldNotBeNull().ShouldContain("expected 1 but was 2");
        found.Told.ShouldContain("do not press again");
        _detector.Look().ShouldBeEmpty();
    }

    [Fact]
    public void ADifferentSignatureOrAnotherFlightIsNotARepeat()
    {
        _failures.Add(Failure("test:A", Start, "aaa111"));
        _failures.Add(Failure("test:B", Start, "bbb222"));
        _failures.Add(Failure("test:A", Start, "ccc333") with { Flight = "PIL2" });

        _detector.Look().ShouldBeEmpty();
    }

    [Fact]
    public void AThirdCardOfTheKindPairsWithTheSecondAndHasATaskOfItsOwn()
    {
        var first = _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red", "run 1");
        _state.CloseCard(first.Id, "pressed", "owner");
        _time.Advance(TimeSpan.FromMinutes(10));
        var second = _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red", "run 2");
        _detector.Look().ShouldHaveSingleItem().Second.ShouldBe(second.Id);
        _state.CloseCard(second.Id, "pressed", "owner");
        _time.Advance(TimeSpan.FromMinutes(10));
        var third = _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red", "run 3");

        var found = _detector.Look().ShouldHaveSingleItem();

        found.Second.ShouldBe(third.Id);
        found.Task.Detail.ShouldNotBeNull().ShouldContain($"[pair: {second.Id} + {third.Id}]");
        _state.Cards().Count(c => c.Kind == CardKinds.RepeatTask).ShouldBe(2);
    }

    [Fact]
    public void ABacklogFoundInOneLookIsOneTaskForItsNewestPair()
    {
        var cards = new List<CardRow>();
        for (var i = 1; i <= 3; i++)
        {
            cards.Add(_state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red", $"run {i}"));
            _state.CloseCard(cards[^1].Id, "pressed", "owner");
            _time.Advance(TimeSpan.FromMinutes(10));
        }

        var found = _detector.Look().ShouldHaveSingleItem();

        found.Second.ShouldBe(cards[2].Id);
        found.Task.Detail.ShouldNotBeNull().ShouldContain($"[pair: {cards[1].Id} + {cards[2].Id}]");
        found.Task.Detail.ShouldNotBeNull().ShouldNotContain($"[pair: {cards[0].Id} +");
        _detector.Look().ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == CardKinds.RepeatTask).ShouldBe(1);
    }

    /// <summary>
    /// PIL1486: cards of one flight raised at the same moment are told apart by their count, not by their text, so PIL1c10 is newer than
    /// PIL1c9 (ordinal order would put it first and pair PIL1c2 with PIL1c9).
    /// </summary>
    [Fact]
    public void SameMomentCardsOfOneFlightPairByTheirCountNotTheirText()
    {
        var state = CardSeeds.State(_time,
            CardSeeds.Card("PIL1c10", Start, CardState.Closed, kind: "pr-checks-failed", subject: "flight/PIL1"),
            CardSeeds.Card("PIL1c2", Start, CardState.Closed, kind: "pr-checks-failed", subject: "flight/PIL1"),
            CardSeeds.Card("PIL1c9", Start, CardState.Closed, kind: "pr-checks-failed", subject: "flight/PIL1"));
        var detector = new RepeatDetector(state, new FailureLedger(), _time);

        var found = detector.Look().ShouldHaveSingleItem();

        found.Second.ShouldBe("PIL1c10");
        found.Task.Detail.ShouldNotBeNull().ShouldContain("[pair: PIL1c9 + PIL1c10]");
    }

    [Fact]
    public void TenCardsOfOneKindOnOneSubjectBeforeTheSwitchCameOnAreOneTaskNotNine()
    {
        // Each is closed before the next, as a pressed card is: an open one of the same kind and subject would take the next as an update.
        for (var i = 1; i <= 10; i++)
        {
            var card = _state.RaiseCard(CardBin.Ring, "pr-checks-failed", "flight/PIL1", "red", $"run {i}");
            _state.CloseCard(card.Id, "pressed", "owner");
            _time.Advance(TimeSpan.FromMinutes(5));
        }
        _state.Cards().Count(c => c.Kind == "pr-checks-failed").ShouldBe(10);

        _detector.Look().ShouldHaveSingleItem();
        _detector.Look().ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == CardKinds.RepeatTask).ShouldBe(1);
    }

    [Fact]
    public void ABacklogOfOneFailureOnAFlightIsOneTaskForItsNewestPair()
    {
        _failures.Add(Failure("test:Some.Test", Start, "aaa111"));
        _failures.Add(Failure("test:Some.Test", Start.AddHours(1), "bbb222"));
        _failures.Add(Failure("test:Some.Test", Start.AddHours(2), "ccc333"));
        _time.Advance(TimeSpan.FromHours(2));

        var found = _detector.Look().ShouldHaveSingleItem();

        found.Task.Detail.ShouldNotBeNull().ShouldContain("bbb222");
        found.Task.Detail.ShouldNotBeNull().ShouldContain("ccc333");
        found.Task.Detail.ShouldNotBeNull().ShouldNotContain("aaa111");
        _detector.Look().ShouldBeEmpty();
    }

    [Fact]
    public void TheInvestigatorsOwnRingsAreNoOccurrenceOfAnything()
    {
        _state.RaiseCard(CardBin.Ring, Investigator.RingKind, "flight/PIL1", "PIL1 needs you", "tried a rerun");
        _time.Advance(TimeSpan.FromHours(1));
        _state.CloseCard(_state.Cards().Single(c => c.Kind == Investigator.RingKind).Id, "seen", "owner");
        _state.RaiseCard(CardBin.Ring, Investigator.RingKind, "flight/PIL1", "PIL1 needs you", "tried again");
        _state.RaiseCard(CardBin.Ring, Investigator.BoundKind, "flight/PIL1", "bound", "x");

        _detector.Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }
}

/// <summary>
/// PIL1493, driven through <see cref="LegCommander"/>: the closures that mark a leg-cap card superseded are the ones the leg verbs
/// write, so the detector's reading of them holds for the cards the node really raises (TIA2576: leg A past the plan, A removed, a
/// renamed leg B planned seconds later).
/// </summary>
public sealed class RepeatDetectorTestsThroughLegCommander : LegCommanderTestsBase
{
    // The flight's own planner: a leg the person plans owes no card (PIL1493's first fault).
    private Task Plan(string name) => _legs.PlanAs(LegPlanning.PlannerOf("TIA1"), "TIA1", name);

    // The plan said two legs and the flight's one free extra is taken, so the next leg its planner adds raises the leg-cap card.
    private async Task PastTheFreeExtra()
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.Planned, "flight/TIA1", "two legs")).Ok.ShouldBeTrue();
        await Plan("extra");
    }

    private IEnumerable<CardRow> CapCards(bool openOnly) =>
        _state.Cards(openOnly).Where(c => c.Kind == LegCommander.LegCapKind && c.Bin != CardBin.Handled);

    [Fact]
    public async Task TheReplacedLegSequenceRaisesNoRepeatTask()
    {
        await PastTheFreeExtra();
        await Plan("a");
        var first = CapCards(openOnly: true).ShouldHaveSingleItem();

        (await Leg(Verbs.RemoveLeg, Verbs.LegTarget("TIA1", "a"))).Ok.ShouldBeTrue();
        await Plan("b");

        _state.Cards(openOnly: false).Single(c => c.Id == first.Id).Outcome.ShouldNotBeNull().ShouldStartWith(LegCommander.SupersededOutcome);
        CapCards(openOnly: true).ShouldHaveSingleItem().Choices.ShouldHaveSingleItem().Target.ShouldBe(Verbs.LegTarget("TIA1", "b"));
        CapCards(openOnly: false).Count().ShouldBe(2);
        new RepeatDetector(_state, new FailureLedger(), TimeProvider.System).Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }

    [Fact]
    public async Task ALegCapCardTheOwnerAnsweredAndAnotherStillRaiseOneRepeatTask()
    {
        await PastTheFreeExtra();
        await Plan("a");
        var first = CapCards(openOnly: true).ShouldHaveSingleItem();
        _state.CloseCard(first.Id, "Leave it", "owner").ShouldBeTrue();

        await Plan("b");

        CapCards(openOnly: false).Count().ShouldBe(2);
        new RepeatDetector(_state, new FailureLedger(), TimeProvider.System).Look().ShouldHaveSingleItem();
        _state.Cards().Count(c => c.Kind == CardKinds.RepeatTask).ShouldBe(1);
    }
}
