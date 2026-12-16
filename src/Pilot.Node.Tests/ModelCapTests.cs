using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A model's own cap (PIL1510): a Fable session stopped on its weekly cap while the account's week read 84 % held every start and said
/// "until 13:00" for a reset six days out. A stop whose window the account's fresh figures read under 90 % is that family's cap, not the
/// account's limit. All in memory, on a manual clock.
/// </summary>
public sealed class ModelCapTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 2, 0, 0, TimeSpan.Zero);
    private const string Mail = "b@example.org";
    private const string Fable = "claude-fable-5-2";

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly TurnOutage _outage;
    private readonly StartGate _gate;

    // The 7-day reset the Fable session stopped on, six days out, and the 5-hour window's, which has room.
    private static readonly DateTimeOffset Week = Start.AddDays(6).AddHours(11);
    private static readonly DateTimeOffset FiveHour = Start.AddHours(3);

    public ModelCapTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _outage = new TurnOutage(_state);
        _gate = new StartGate(_state, _time) { Outage = _outage };
        _state.HoldSource = _gate.CurrentHold;
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    private CardRow[] Open(string kind) => _state.Cards(openOnly: true).Where(c => c.Kind == kind).ToArray();

    private static UsageRow Figures(DateTimeOffset readAt, double week, DateTimeOffset? weekReset = null, double fiveHour = 30) => new()
    {
        Account = new AccountRow { Email = Mail },
        FiveHour = new UsageWindow { UsedPercent = fiveHour, ResetsAt = FiveHour },
        SevenDay = new UsageWindow { UsedPercent = week, ResetsAt = weekReset ?? Week },
        ReadAt = readAt,
    };

    private static SessionRow Row(string id, string model, DateTimeOffset startedAt) => new()
    {
        Id = id, SessionId = $"{id}-0000-4000-8000-000000000000", Name = $"de1-{id}", Kind = SessionKind.Background, Cwd = "/work/tw",
        Role = SessionRole.Worker, Flight = "TIA3", ContextTokens = 1_000, ContextWindow = 200_000, State = SessionState.Idle,
        SpendWeighted = 0, StartedAt = startedAt, Model = model, Account = Mail,
    };

    private static SessionRow Stopped(string id, string model, DateTimeOffset until) =>
        Row(id, model, Start.AddHours(-1)) with { Gone = true, ApiError = "usage_limit_reached", ApiErrorResetsAt = until };

    private void Judge()
    {
        var sessions = _state.Sessions();
        _outage.JudgeLimit(sessions, Now);
        _outage.Look(sessions, Now, _state.Usage());
    }

    // The Fable session of tianwen-c3 stopped on the weekly cap while the week read 84 %.
    private CardRow OpenFableCap(double week = 84)
    {
        _state.PutUsage(Figures(Start.AddMinutes(-1), week));
        _state.PutSession(Stopped("c3000000", Fable, Week));
        Judge();
        return Open(TurnOutage.ModelCapCardKind).ShouldHaveSingleItem();
    }

    [Fact]
    public void AFableStopOnItsWeeklyCapWhileTheWeekReads84HoldsNoOtherFamilyAndRaisesOneModelCapCard()
    {
        var card = OpenFableCap();

        _outage.LimitUntil.ShouldBeNull();
        _outage.IsOpen.ShouldBeFalse();
        _gate.CheckLimit().ShouldBeNull();
        _gate.CurrentHold().ShouldBeNull();
        _gate.HoldBecause("opus", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits", model: "opus").ShouldBeNull();
        _gate.HoldBecause("sonnet", 95, 100, "reviewer-start", "flight/TIA2", "TIA2 waits", model: "sonnet").ShouldBeNull();
        Open(TurnOutage.LimitCardKind).ShouldBeEmpty();

        card.Kind.ShouldBe(TurnOutage.ModelCapCardKind);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldBe($"Fable's weekly cap until {LocalMoment.Of(Week, Start)}");
        LocalMoment.Of(Week, Start).ShouldNotBe(Week.ToLocalTime().ToString("HH:mm"), "a reset six days out names its day");
        card.Summary.ShouldNotBeNull().ShouldContain("de1-c3000000 stopped on usage_limit_reached");
        card.Summary.ShouldContain("the account's week reads 84 %");
        card.Summary.ShouldContain("Usage: figures read");
        card.Summary.ShouldContain("Only starts on Fable wait");
        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Mark it read", Verbs.Dismiss), ("Lift the cap", Verbs.LiftLimit)]);
        CardSummaries.For(TurnOutage.ModelCapCardKind, card.Subject, card.Title, card.Choices).ShouldStartWith("One model family is on its own");

        _outage.CapOf("Fable", Now).ShouldNotBeNull().Until.ShouldBe(Week);
        _outage.CapOf("Fable", Now).ShouldNotBeNull().Say.ShouldBe($"Fable is on its weekly cap until {LocalMoment.Of(Week, Now)}, so a start on Fable waits until then");
        _outage.CapOf("Opus", Now).ShouldBeNull();
        _outage.CapOf(null, Now).ShouldBeNull();

        // Judged again, it is the same cap and the same card.
        _time.Advance(TimeSpan.FromMinutes(2));
        Judge();
        Open(TurnOutage.ModelCapCardKind).ShouldHaveSingleItem().Id.ShouldBe(card.Id);
    }

    [Fact]
    public void AFiveHourCapIsNamedSoAndReadsTheFiveHourWindow()
    {
        _state.PutUsage(Figures(Start.AddMinutes(-1), 40, fiveHour: 70));
        _state.PutSession(Stopped("c3000000", Fable, FiveHour));
        Judge();

        var card = Open(TurnOutage.ModelCapCardKind).ShouldHaveSingleItem();
        card.Title.ShouldBe($"Fable's 5-hour cap until {LocalMoment.Of(FiveHour, Start)}");
        card.Summary.ShouldNotBeNull().ShouldContain("the account's 5-hour window reads 70 %");
        _outage.LimitUntil.ShouldBeNull();
    }

    [Theory]
    [InlineData(95, 1)]
    [InlineData(90, 1)]
    [InlineData(84, 40)]
    public void AWeekAtOrOverNinetyOrFiguresNoLongerFreshOpenTheAccountLimitAsBefore(double week, int minutesOld)
    {
        _state.PutUsage(Figures(Start.AddMinutes(-minutesOld), week));
        _state.PutSession(Stopped("c3000000", Fable, Week));
        Judge();

        _outage.LimitUntil.ShouldBe(Week);
        _gate.CheckLimit().ShouldNotBeNull();
        Open(TurnOutage.LimitCardKind).ShouldHaveSingleItem();
        Open(TurnOutage.ModelCapCardKind).ShouldBeEmpty();
        _outage.Caps.ShouldBeEmpty();
    }

    [Fact]
    public void NoFiguresAtAllOpenTheAccountLimitAsBefore()
    {
        _state.PutSession(Stopped("c3000000", Fable, Week));
        Judge();

        _outage.LimitUntil.ShouldBe(Week);
        Open(TurnOutage.ModelCapCardKind).ShouldBeEmpty();
    }

    [Fact]
    public void ARowOfUnknownFamilyOrAStopMatchingNoWindowOpensTheAccountLimit()
    {
        _state.PutUsage(Figures(Start.AddMinutes(-1), 84));
        _state.PutSession(Stopped("un000000", "mystery", Week));
        Judge();
        _outage.LimitUntil.ShouldBe(Week);
        Open(TurnOutage.ModelCapCardKind).ShouldBeEmpty();

        var outage = new TurnOutage(_state);
        var state = _state;
        state.PutSession(Stopped("un000000", Fable, Start.AddHours(2)));
        outage.JudgeLimit(state.Sessions(), Now);
        outage.LimitUntil.ShouldBe(Start.AddHours(2), "a spend limit's reset is no window's");
        outage.Caps.ShouldBeEmpty();
    }

    [Fact]
    public void AModelCapCardAndAFiveHourAccountLimitCardWithinADayRaiseNoRepeatTask()
    {
        var first = OpenFableCap();
        _time.Advance(TimeSpan.FromHours(1));
        // A spend limit with no family: the account's own card.
        _state.PutSession(Stopped("sp000000", "mystery", Now.AddHours(1)) with { StartedAt = Now });
        Judge();
        Open(TurnOutage.LimitCardKind).ShouldHaveSingleItem();

        // The cap lifted, and Fable stopped again in a later window: a second model-cap card on the same subject.
        _time.Advance(TimeSpan.FromHours(3));
        _outage.Lift(Now, "you", "test").ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(1));
        var later = Week.AddDays(7);
        _state.PutUsage(Figures(Now, 10, later));
        _state.PutSession(Stopped("c3100000", Fable, later) with { StartedAt = Now });
        Judge();
        Open(TurnOutage.ModelCapCardKind).ShouldHaveSingleItem().Id.ShouldNotBe(first.Id);
        _state.Cards().Count(c => c.Kind == TurnOutage.ModelCapCardKind).ShouldBe(2);

        RepeatDetector.RecurringKinds.ShouldContain(TurnOutage.ModelCapCardKind);
        new RepeatDetector(_state, new FailureLedger(), _time).Look().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == CardKinds.RepeatTask);
    }

    [Fact]
    public void ACapEndsAtItsReset()
    {
        var card = OpenFableCap();
        var ended = new List<string>();
        _outage.CapEnded += ended.Add;

        _time.Advance(Week - Now + TimeSpan.FromMinutes(1));
        Judge();

        _outage.Caps.ShouldBeEmpty();
        _outage.CapOf("Fable", Now).ShouldBeNull();
        ended.ShouldBe(["Fable"]);
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldNotBeNull().ShouldStartWith("Fable's weekly cap ended at ");
    }

    [Fact]
    public void ACapEndsWhenAFableSessionAnswersATurnAskedAfterItWasSeenAndItsRowDoesNotReopenIt()
    {
        var card = OpenFableCap();
        _time.Advance(TimeSpan.FromMinutes(5));
        // An Opus turn proves nothing of Fable's cap, and a Fable answer to a request sent before the cap was seen neither.
        _state.PutSession(Row("op000000", "claude-opus-5-5", Start.AddMinutes(1)) with { LastRequestAt = Now, LastResponseAt = Now });
        _state.PutSession(Row("st000000", Fable, Start.AddHours(-3)) with { LastRequestAt = Start.AddMinutes(-1), LastResponseAt = Now });
        Judge();
        _outage.CapOf("Fable", Now).ShouldNotBeNull();

        _time.Advance(TimeSpan.FromMinutes(1));
        _state.PutSession(Row("fb000000", Fable, Start.AddMinutes(2)) with { LastRequestAt = Now, LastResponseAt = Now });
        Judge();

        _outage.Caps.ShouldBeEmpty();
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe("de1-fb000000 answered a turn on Fable after the cap was seen, so the cap no longer holds");
        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();
        _outage.Caps.ShouldBeEmpty();
        _outage.LimitUntil.ShouldBeNull();
        Open(TurnOutage.ModelCapCardKind).ShouldBeEmpty();
    }

    [Fact]
    public void ACapEndsWhenFreshFiguresShowItsWindowWasReset()
    {
        var card = OpenFableCap();
        _time.Advance(TimeSpan.FromMinutes(5));
        _state.PutUsage(Figures(Now, 2, Week.AddDays(7)));
        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();

        _outage.Caps.ShouldBeEmpty();
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldNotBeNull().ShouldContain("the account's week was reset");
        // The stopped row matches no window now; it began before the end, so it opens neither a cap nor the account limit.
        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();
        _outage.LimitUntil.ShouldBeNull();
        _outage.Caps.ShouldBeEmpty();
    }

    [Fact]
    public void ACapWidensToTheAccountLimitWhenLaterFiguresReadItsWindowAtNinety()
    {
        var card = OpenFableCap();
        _time.Advance(TimeSpan.FromMinutes(5));
        _state.PutUsage(Figures(Now, 90));
        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();

        _outage.Caps.ShouldBeEmpty();
        _outage.LimitUntil.ShouldBe(Week);
        _gate.CheckLimit().ShouldNotBeNull();
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe("the account's week now reads 90 %, so it is the account's usage limit");
        Open(TurnOutage.LimitCardKind).ShouldHaveSingleItem().Summary.ShouldNotBeNull().ShouldContain("the account's week now reads 90 %");

        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();
        _outage.LimitUntil.ShouldBe(Week);
        Open(TurnOutage.ModelCapCardKind).ShouldBeEmpty();
    }

    [Fact]
    public void AnotherFamilyStoppedInTheSameWindowKeepsACapEachWhileTheFiguresReadUnderNinety()
    {
        // Every model's weekly cap resets with the account's week, so an Opus cap in the same week shares Fable's reset by design.
        var card = OpenFableCap();
        _time.Advance(TimeSpan.FromMinutes(5));
        _state.PutSession(Stopped("op000000", "claude-opus-5-5", Week.AddMinutes(2)) with { StartedAt = Now });
        Judge();

        _outage.LimitUntil.ShouldBeNull();
        _gate.CheckLimit().ShouldBeNull();
        _outage.Caps.Select(c => c.Family).ShouldBe(["Fable", "Opus"]);
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBeNull();
        Open(TurnOutage.ModelCapCardKind).Select(c => c.Subject).ShouldBe(["node/Fable", "node/Opus"], ignoreOrder: true);
        Open(TurnOutage.LimitCardKind).ShouldBeEmpty();
        _gate.HoldBecause("fable", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits", model: Fable).ShouldNotBeNull();
        _gate.HoldBecause("opus", 95, 100, "worker-start", "flight/TIA2", "TIA2 waits", model: "claude-opus-5-5").ShouldNotBeNull();
        _gate.HoldBecause("sonnet", 95, 100, "reviewer-start", "flight/TIA3", "TIA3 waits", model: "claude-sonnet-5-5").ShouldBeNull();

        // Figures that then read the week at 90 % widen both caps to the account limit, which holds every start.
        _time.Advance(TimeSpan.FromMinutes(5));
        _state.PutUsage(Figures(Now, 90));
        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();
        _outage.Caps.ShouldBeEmpty();
        _outage.LimitUntil.ShouldNotBeNull();
        _gate.HoldBecause("sonnet", 95, 100, "reviewer-start", "flight/TIA3", "TIA3 waits", model: "claude-sonnet-5-5").ShouldNotBeNull();
    }

    [Fact]
    public void FiguresWrittenAMomentBeforeTheStopStillOpenTheCapAndTheNextFiguresCorrectIt()
    {
        // #1510: the figures reading the week at 84 % were on disk before Fable stopped. Freshness alone decides, so they open the cap.
        _state.PutUsage(Figures(Start.AddMinutes(-3), 84));
        _state.PutSession(Stopped("c3000000", Fable, Week) with { LastRequestAt = Start.AddMinutes(-1), LastResponseAt = Start });
        Judge();
        _outage.CapOf("Fable", Now).ShouldNotBeNull().Until.ShouldBe(Week);
        _outage.LimitUntil.ShouldBeNull();

        // Had the account's week been full, the next figures written after the stop say so, and the cap is the account's limit.
        _time.Advance(TimeSpan.FromMinutes(2));
        _state.PutUsage(Figures(Now, 100));
        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();
        _outage.Caps.ShouldBeEmpty();
        _outage.LimitUntil.ShouldBe(Week);
    }

    [Fact]
    public void AnAccountLimitThatFiguresEndWithoutAResetHandsOverToItsFamilysCapUntilTheSameReset()
    {
        _state.PutUsage(Figures(Start.AddMinutes(-1), 95));
        _state.PutSession(Stopped("c3000000", Fable, Week));
        Judge();
        _outage.LimitUntil.ShouldBe(Week);

        _time.Advance(TimeSpan.FromMinutes(5));
        // The source says the week reads 84 % on the same reset (a lower reading of one window is taken only from it).
        _state.PutUsage(Figures(Now, 84), authoritative: true);
        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();

        _outage.LimitUntil.ShouldBeNull();
        _outage.CapOf("Fable", Now).ShouldNotBeNull().Until.ShouldBe(Week);
        Open(TurnOutage.ModelCapCardKind).ShouldHaveSingleItem();
    }

    [Fact]
    public void AFableCapHoldsAStartOnFableWithADatedSayKeyedSoItIsSaidOnceAndNoOtherFamily()
    {
        OpenFableCap();
        var say = $"Fable is on its weekly cap until {LocalMoment.Of(Week, Now)}, so a start on Fable waits until then";

        var held = _gate.HoldBecause("fable-start", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits", model: Fable).ShouldNotBeNull();
        held.Say.ShouldBe(say);
        held.Resets.ShouldBe(Week);
        _gate.HoldBecause("fable-start", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits", model: Fable).ShouldNotBeNull();
        _state.Cards().Count(c => c.Kind == "worker-start" && c.Cause == $"fable-start:{Week.ToUnixTimeSeconds()}:2").ShouldBe(1);
        _gate.Hold("fable-alias", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits", model: "claude-fable-5-2[1m]").ShouldBeTrue();
        _gate.HeldAnswer(held).ShouldContain(say);

        _gate.HoldBecause("opus", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits", model: "claude-opus-5-5").ShouldBeNull();
        _gate.HoldBecause("sonnet", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits", model: "sonnet").ShouldBeNull();
        // A start that names no model is held by no cap, and the snapshot's hold stays the account's.
        _gate.HoldBecause("none", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits").ShouldBeNull();
        _gate.CheckLimit(null).ShouldBeNull();
        _gate.CurrentHold().ShouldBeNull();
    }

    [Fact]
    public void TheAccountLimitStillHoldsEveryStartWhateverItsModel()
    {
        _outage.OpenLimit(Week, "test", Now);

        _gate.HoldBecause("opus", 95, 100, "worker-start", "flight/TIA1", "TIA1 waits", model: "opus").ShouldNotBeNull();
        _gate.HoldBecause("none", 95, 100, "worker-start", "flight/TIA2", "TIA2 waits").ShouldNotBeNull();
    }

    [Fact]
    public void TheCardSaysWhatTheCapHoldsOnThisNode()
    {
        var roles = new RoleModels(null);
        roles.HoldsOnFamily("Fable").ShouldBeFalse();
        roles.HoldsOnFamily("Opus").ShouldBeTrue();
        roles.HoldsOnFamily("Sonnet").ShouldBeTrue();

        var here = new NodeState(new InMemoryJournal(), _time);
        var outage = new TurnOutage(here) { Holds = roles.HoldsOnFamily };
        here.PutUsage(Figures(Start.AddMinutes(-1), 84));
        here.PutSession(Stopped("c3000000", Fable, Week));
        outage.JudgeLimit(here.Sessions(), Now);
        outage.Look(here.Sessions(), Now, here.Usage());

        var card = here.Cards(openOnly: true).Single(c => c.Kind == TurnOutage.ModelCapCardKind);
        card.Summary.ShouldNotBeNull().ShouldContain("No role's range on this node reaches Fable, so it holds nothing here");
        card.Summary.ShouldNotContain("Only starts on Fable wait");
    }

    [Fact]
    public void LiftingEndsAnOpenCap()
    {
        var card = OpenFableCap();
        _time.Advance(TimeSpan.FromMinutes(5));

        _outage.Lift(Now, "you", "the cap is not Fable's").ShouldBeTrue();

        _outage.Caps.ShouldBeEmpty();
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe("lifted by you: the cap is not Fable's");
        _time.Advance(TimeSpan.FromMinutes(1));
        Judge();
        _outage.Caps.ShouldBeEmpty();
        _outage.Lift(Now, "you", null).ShouldBeFalse();
    }
}
