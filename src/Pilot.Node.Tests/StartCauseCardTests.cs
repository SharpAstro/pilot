using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Starts that fail for one cause are one card (PIL191): a start whose launcher knows why it failed (a folder Claude Code does not trust, or
/// claude that cannot be run) is a line and a Start again choice on one Ring card about that cause, not a ring each. In memory, on a fake
/// launcher and FakeRepoGit: nothing here starts a process or waits on a clock.
/// </summary>
public sealed class StartCauseCardTests : LegCommanderTestsBase
{
    private const string Folder = @"C:\work\tianwen";

    private static StartCauseException Untrusted(string folder = Folder) =>
        new(StartCauseKind.UntrustedFolder, folder, $"claude --bg did not start du1-x (1): Workspace not trusted. Run claude in {folder} once");

    private async Task MakeFlights(params int[] numbers)
    {
        foreach (var n in numbers)
        {
            (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = [n.ToString(System.Globalization.CultureInfo.InvariantCulture), $"Flight {n}"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        }
    }

    private async Task PlanLegOf(string code, string name) =>
        (await Leg(Verbs.PlanLeg, $"flight/{code}", $"name={name}", "goal=Do it", "done-when=It is done")).Ok.ShouldBeTrue();

    private CardRow[] Causes() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == CardKinds.StartCause)];

    // The Start again choices of a card: an untrusted folder's card carries Trust first (TrustFixTests), which is no start.
    private static CardChoice[] Starts(CardRow card) => [.. card.Choices.Where(c => c.Verb != Verbs.Setup)];

    private CardRow Cause() => Causes().ShouldHaveSingleItem();

    // The four starts of the issue: a planner and a worker of each of two flights, all in one repo, all refused for the same folder.
    private async Task FourStartsFail()
    {
        await MakeFlights(1, 2);
        await PlanLegOf("TIA1", "parser");
        await PlanLegOf("TIA2", "moons");
        _workers.Fail = Untrusted();
        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeFalse();
        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeFalse();
        (await Leg(Verbs.PlanFlight, "flight/TIA2")).Ok.ShouldBeFalse();
        (await Leg(Verbs.StartLeg, "flight/TIA2/moons")).Ok.ShouldBeFalse();
    }

    [Fact]
    public async Task FourStartsFailingWithAnUntrustedFolderAreOneRingCard()
    {
        await FourStartsFail();

        var card = Causes().ShouldHaveSingleItem();
        card.Kind.ShouldBe(CardKinds.StartCause);
        card.Bin.ShouldBe(CardBin.Ring);
        card.Subject.ShouldBe(Verbs.RepoTarget(Folder));
        card.Title.ShouldBe($"Workspace not trusted: 4 starts wait on {Folder}");
        card.Detail.ShouldNotBeNull().ShouldContain("Claude Code does not trust");
        card.Detail.Split('\n').Count(l => l.Contains("(failed ", StringComparison.Ordinal)).ShouldBe(4);
        foreach (var what in new[] { "du1-tia1-plan, to plan TIA1's legs", "du1-tia2-plan, to plan TIA2's legs" })
        {
            card.Detail.ShouldContain(what);
        }
        card.Detail.ShouldContain("on TIA1/parser");
        card.Detail.ShouldContain("on TIA2/moons");
        Starts(card).Length.ShouldBe(4);
        card.Choices.Select(c => c.Label).Distinct().Count().ShouldBe(5);
        card.Choices[0].Verb.ShouldBe(Verbs.Setup);
        Starts(card).Select(c => c.Verb).Order().ShouldBe([Verbs.PlanFlight, Verbs.PlanFlight, Verbs.StartLeg, Verbs.StartLeg]);
        // No start-failed card of its own for any of them.
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.StartFailedKind);
    }

    [Fact]
    public async Task AFifthStartUpdatesThatCardAndAStartForAnotherFolderRingsItsOwn()
    {
        await FourStartsFail();
        var first = Cause();
        await MakeFlights(3);

        (await Leg(Verbs.PlanFlight, "flight/TIA3")).Ok.ShouldBeFalse();

        var card = Cause();
        card.Id.ShouldBe(first.Id);
        card.Title.ShouldBe($"Workspace not trusted: 5 starts wait on {Folder}");
        Starts(card).Length.ShouldBe(5);

        // The same start refused again is its own line, not a second one.
        (await Leg(Verbs.PlanFlight, "flight/TIA3")).Ok.ShouldBeFalse();
        Cause().Title.ShouldBe($"Workspace not trusted: 5 starts wait on {Folder}");

        // Another folder is another cause: its own card.
        await MakeFlights(4);
        _workers.Fail = Untrusted(@"C:\work\other");
        (await Leg(Verbs.PlanFlight, "flight/TIA4")).Ok.ShouldBeFalse();

        var cards = Causes();
        cards.Length.ShouldBe(2);
        cards.Single(c => c.Subject == Verbs.RepoTarget(@"C:\work\other")).Title.ShouldBe(@"Workspace not trusted: 1 start waits on C:\work\other");
        cards.Single(c => c.Subject == Verbs.RepoTarget(Folder)).Choices.Count(c => c.Verb != Verbs.Setup).ShouldBe(5);
    }

    [Fact]
    public async Task ClaudeThatCannotBeRunIsOneCardAboutTheNode()
    {
        await MakeFlights(1, 2);
        _workers.Fail = new StartCauseException(StartCauseKind.ClaudeNotRunnable, null, "claude could not be run to start du1-tia1-plan: not found");

        (await Leg(Verbs.PlanFlight, "flight/TIA1")).Ok.ShouldBeFalse();
        (await Leg(Verbs.PlanFlight, "flight/TIA2")).Ok.ShouldBeFalse();

        var card = Cause();
        (card.Subject, card.Bin).ShouldBe((Verbs.NodeTarget, CardBin.Ring));
        card.Title.ShouldBe("claude cannot be run: 2 starts wait");
        card.Choices.Length.ShouldBe(2);
    }

    [Fact]
    public async Task AFailureNoOneClassifiedStillRingsItsOwnStartFailedCard()
    {
        await MakeFlights(1);
        await PlanLegOf("TIA1", "parser");
        _workers.Fail = new FlightException("claude refused to start");

        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeFalse();

        Causes().ShouldBeEmpty();
    }

    [Fact]
    public async Task AStartThatComesUpDropsItsLineAndTheCardClosesNamingTheStartedSessionsWhenNoneIsLeft()
    {
        await FourStartsFail();
        _workers.Fail = null;
        var card = Cause();

        // A start pressed from the card, as the node runs a choice: only its own line goes.
        var plan1 = card.Choices.Single(c => c.Verb == Verbs.PlanFlight && c.Target == "flight/TIA1");
        (await Leg(plan1.Verb, plan1.Target, plan1.Args)).Ok.ShouldBeTrue();
        await _legs.WhenNotStartingAsync("TIA1", TimeSpan.FromSeconds(20), Ct);
        var after = Cause();
        after.Id.ShouldBe(card.Id);
        after.Title.ShouldBe($"Workspace not trusted: 3 starts wait on {Folder}");
        after.Choices.ShouldNotContain(c => c.Target == "flight/TIA1" && c.Verb == Verbs.PlanFlight);
        after.Detail.ShouldNotBeNull().ShouldNotContain("du1-tia1-plan");

        // One that comes up from a later command, not from the card, drops its line the same way.
        (await Leg(Verbs.PlanFlight, "flight/TIA2")).Ok.ShouldBeTrue();
        await _legs.WhenNotStartingAsync("TIA2", TimeSpan.FromSeconds(20), Ct);
        Starts(Cause()).Length.ShouldBe(2);

        foreach (var choice in Starts(Cause()))
        {
            (await Leg(choice.Verb, choice.Target, choice.Args)).Ok.ShouldBeTrue();
            var code = choice.Target.Split('/')[1];
            await _legs.WhenNotStartingAsync(code, TimeSpan.FromSeconds(20), Ct);
        }

        Causes().ShouldBeEmpty();
        var closed = _state.Cards().Single(c => c.Kind == CardKinds.StartCause);
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldContain("du1-tia1-plan");
        closed.Outcome.ShouldContain("du1-tia2-plan");
    }

    [Fact]
    public async Task ALandedOrWithdrawnFlightsLineGoes()
    {
        await FourStartsFail();
        await MakeFlights(3);
        (await Leg(Verbs.PlanFlight, "flight/TIA3")).Ok.ShouldBeFalse();
        Starts(Cause()).Length.ShouldBe(5);

        // The node marks a flight landed, then closes its cards: its two lines leave with it.
        _state.PutFlight(_state.Flights().Single(f => f.Code == "TIA1") with { State = FlightState.Landed });
        _state.CloseCardsAbout(Verbs.FlightTarget("TIA1"), "TIA1 landed");

        var card = Cause();
        card.Title.ShouldBe($"Workspace not trusted: 3 starts wait on {Folder}");
        card.Choices.ShouldNotContain(c => c.Target.StartsWith("flight/TIA1", StringComparison.Ordinal));

        // A flight withdrawn (landed too, as the node records it) leaves the same way, and the last line closes the card.
        foreach (var code in new[] { "TIA2", "TIA3" })
        {
            _state.PutFlight(_state.Flights().Single(f => f.Code == code) with { State = FlightState.Landed });
            _state.CloseCardsAbout(Verbs.FlightTarget(code), $"{code} withdrawn");
        }

        Causes().ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == CardKinds.StartCause).Outcome.ShouldNotBeNull().ShouldContain("no start waits");
    }

    [Fact]
    public async Task APersonsDismissalOfTheCardHoldsAndTheNextBlockedStartRaisesNothing()
    {
        await FourStartsFail();
        var card = Cause();
        _state.CloseCard(card.Id, "dismissed: I will trust it", "person").ShouldBeTrue();
        await MakeFlights(3);

        (await Leg(Verbs.PlanFlight, "flight/TIA3")).Ok.ShouldBeFalse();

        Causes().ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == CardKinds.StartCause).ShouldBe(1);
    }

    [Fact]
    public async Task AStartPressedFromTheCardKeepsTheCardOpenForTheOthers()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        // The card's choices run as commands; a start needs a plane, so each Start again here is a dismissal of another card, which the node
        // runs the same way: the choice that was pressed runs, and the card it was pressed on stays open with the others.
        var one = node.State.RaiseCard(CardBin.ForYou, "probe", Verbs.NodeTarget, "one");
        var two = node.State.RaiseCard(CardBin.ForYou, "probe-two", Verbs.NodeTarget, "two");
        var card = node.State.RaiseCard(CardBin.Ring, CardKinds.StartCause, Verbs.RepoTarget(Folder), "Workspace not trusted: 2 starts wait on " + Folder, "detail",
            [
                new CardChoice { Label = "Start again: first", Verb = Verbs.Dismiss, Target = Verbs.CardTarget(one.Id) },
                new CardChoice { Label = "Start again: second", Verb = Verbs.Dismiss, Target = Verbs.CardTarget(two.Id) },
            ]);

        var pressed = await node.App.Services.GetRequiredService<NodeCommands>().RunAsync(
            new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = ["Start again: first"], Who = "cli" }, Ct);

        pressed.Ok.ShouldBeTrue(pressed.Error);
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Open);
        node.State.Cards().Single(c => c.Id == card.Id).Answering.ShouldBeNull();
    }

    [Fact]
    public async Task ALegTurningFlyingWhileACauseCardIsOpenAndALandingAtOnceNeverDeadlockTheNode()
    {
        await FourStartsFail();
        var leg = _state.Legs("TIA1").Single(l => l.Name == "parser");

        // PutLeg closes the flight's planned cards under the state's lock; the cause card's drop takes its own lock first elsewhere (a landing,
        // a start failing). Both at once must finish, the drop running once the state's lock is free.
        var putting = Task.Run(() => _state.PutLeg(leg with { State = LegState.Flying }), Ct);
        var landing = Task.Run(() => _state.CloseCardsAbout(Verbs.FlightTarget("TIA2"), "landed"), Ct);
        var failing = Task.Run(async () => await Leg(Verbs.PlanFlight, "flight/TIA2"), Ct);

        await Task.WhenAll(putting, landing, failing).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Causes().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ACardClosedUnderTheStatesLockTellsItsListenerOnceTheLockIsFreeNotInsideIt()
    {
        var told = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _state.CardsAboutClosed += _ => told.TrySetResult(true);
        await MakeFlights(1);
        _state.RaiseCard(CardBin.Ring, LegCommander.PlannedKind, Verbs.FlightTarget("TIA1"), "planned");
        var leg = new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };
        _state.PutLeg(leg);

        _state.PutLeg(leg with { State = LegState.Flying });

        (await told.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeTrue();
    }
}
