using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2167: an investigator's outcome never leaves a nothing-to-plan flight parked with no open card: action and issue move the card to For you,
/// ring rings it, a wait for a PR closes it, and the watch raises again a card the node closed. All on fakes and the manual clock.
/// </summary>
public sealed class NothingToPlanOutcomeTests : LegCommanderTestsBase
{
    private const string Evidence = "PR #812 already added the verb and its tests on main (commit 1a2b3c4)";
    private const string Why = "the PR #812 holds it, as commit 1a2b3c4 shows";
    private const string Fix = "e7320fad0c1b2a3948576655443322110099aabb";

    private readonly Investigator _investigator;

    public NothingToPlanOutcomeTests()
    {
        var settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        _investigator = new Investigator(_state, _workers, new RoleModels(settings), new StartGate(_state, _clock), new FailureLedger(), _clock) { Machine = "DU1" };
        _state.Investigations = _investigator;
        _state.PutFlight(new FlightRow
        {
            Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/pil9", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = _clock.GetUtcNow().AddHours(-3), AdmittedAt = _clock.GetUtcNow().AddHours(-3),
        });
    }

    private Task<CommandResult> Say(string who, params string[] args) =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.NothingToPlan, Target = "flight/PIL9", Args = args, Who = who }, Ct);

    private FlightRow Flight() => _state.Flights().Single();

    private CardRow[] Cards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NothingToPlanKind)];

    private async Task<string> ReportedAndHeldAsync()
    {
        (await Say("planner", Evidence)).Ok.ShouldBeTrue();
        await _investigator.SettledAsync();
        var card = Cards().ShouldHaveSingleItem();
        (card.Bin, Investigator.IsHeld(card.Detail)).ShouldBe((CardBin.Handled, true));
        Flight().InvestigatorHold.ShouldNotBeNull();
        return _investigator.Runs.ShouldHaveSingleItem().Name;
    }

    [Theory]
    [InlineData(Investigator.ActionOutcome)]
    [InlineData(Investigator.IssueOutcome)]
    public async Task ActionAndIssueLeaveTheCardOpenInForYouWithTheRunsWords(string outcome)
    {
        var name = await ReportedAndHeldAsync();

        _investigator.Outcome(name, "PIL9", outcome, Why).ShouldBeNull();

        var card = Cards().ShouldHaveSingleItem();
        (card.State, card.Bin).ShouldBe((CardState.Open, CardBin.ForYou));
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldStartWith(Investigator.LeftPrefix + Why);
        detail.ShouldContain(Evidence);
        Investigator.IsHeld(detail).ShouldBeFalse();
        card.Choices.Length.ShouldBe(3);
        Flight().InvestigatorHold.ShouldBeNull();
    }

    [Fact]
    public async Task RingStillRingsTheCard()
    {
        var name = await ReportedAndHeldAsync();

        _investigator.Outcome(name, "PIL9", Investigator.RingOutcome, "Tried: read main (commit 1a2b3c4). Needed: withdraw PIL9.").ShouldBeNull();

        var card = Cards().ShouldHaveSingleItem();
        (card.State, card.Bin).ShouldBe((CardState.Open, CardBin.Ring));
        Flight().InvestigatorHold.ShouldBeNull();
    }

    [Fact]
    public async Task AWaitTheInvestigatorRecordedClosesTheCardAndTheFlightWaits()
    {
        var name = await ReportedAndHeldAsync();
        _github.PrCommits[12] = new PullRequestCommits(GhAnswers.RestPullRequest("open", 12, Fix, "https://github.com/o/pilot/pull/12", null), [Fix]);
        (await Say(name, Verbs.FixPrArg + "12", Verbs.FixPrCommitArg + "e7320fa", "PR #12 holds the whole fix")).Ok.ShouldBeTrue();

        _investigator.Outcome(name, "PIL9", Investigator.ActionOutcome, "recorded the wait for PR #12").ShouldBeNull();

        Cards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
        FlightWaiting.WaitsForFixPr(Flight()).ShouldBeTrue();
        Flight().InvestigatorHold.ShouldBeNull();
    }

    [Fact]
    public void TheNodeTakesNothingToPlanFromAnInvestigatorAndItsBriefNamesIt()
    {
        var command = new CommandRequest { Verb = Verbs.NothingToPlan, Target = "flight/PIL9", Args = [Verbs.FixPrArg + "12", Evidence], Who = "du1-investigate-pil9", Agent = true };

        var standing = Standing.Of(command, _state, "du1-watchtower");

        standing.Kind.ShouldBe(StandingKind.Investigator);
        standing.Refusal(command, _state).ShouldBeNull();
        var brief = Briefs.Investigator(command.Who, "PIL9", "flight/PIL9", [InvestigationTrigger.Ring], [], "pilot");
        brief.ShouldContain("pilot flight nothing-to-plan PIL9 --pr <n> --commit <sha>");
        brief.ShouldContain("Needed: withdraw PIL9");
    }

    private LegWatch Watch() => new(_state, (command, _) => Task.FromResult(_state.Complete(command, null)), _clock)
    {
        Pilot = "pilot",
        StartedPlanner = _ => null,
        StopPlanner = (_, _) => Task.CompletedTask,
        RestartPlanner = (_, _) => Task.CompletedTask,
        RaiseNothingToPlanAgain = _legs.RaiseNothingToPlanAgainAsync,
    };

    // What an older node left: the report on the flight, and its card closed by the node when the investigator ended.
    private async Task ParkAsync(string closedBy, string outcome)
    {
        _state.Investigations = null;
        (await Say("planner", Evidence)).Ok.ShouldBeTrue();
        _state.CloseCard(Cards().ShouldHaveSingleItem().Id, outcome, closedBy).ShouldBeTrue();
        _clock.Advance(LegWatch.NothingToPlanCardGrace);
    }

    private async Task LookThriceAsync(LegWatch watch)
    {
        for (var i = 0; i < 3; i++)
        {
            await watch.LookAsync(Ct);
            _clock.Advance(watch.PlanGrace);
        }
    }

    [Fact]
    public async Task AFlightParkedByAnOlderNodeGetsOneCardInForYouAndNoSecondOne()
    {
        await ParkAsync("node", Investigator.QuietOutcome);
        var watch = Watch();

        await LookThriceAsync(watch);

        var card = Cards().Where(c => c.State == CardState.Open).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Choices.Length.ShouldBe(3);
        _state.CloseCard(card.Id, Investigator.QuietOutcome, "node");
        await LookThriceAsync(watch);
        Cards().ShouldAllBe(c => c.State == CardState.Closed);
        Cards().Length.ShouldBe(2);
    }

    [Fact]
    public async Task ACardAPersonDismissedIsNotRaisedAgain()
    {
        await ParkAsync("seb", "dismissed");

        await LookThriceAsync(Watch());

        Cards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
    }
}
