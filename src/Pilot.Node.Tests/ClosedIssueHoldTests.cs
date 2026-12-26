using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1442: a flight whose issue someone else closed (SE1's PIL1403 after the hand PR #1404 closed #1403) is held at its next step,
/// its plan and start cards close, and one For-you card says what closed it and offers to withdraw it or keep it flying. Pure: the sweep
/// is driven with the repo watch's open-issue and open-PR numbers, on a fake GitHub, with no process.
/// </summary>
public sealed class ClosedIssueHoldTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly FakeGitHub _github = new();

    private FlightRow Fly(int issue, int? pr = null, string? foldedInto = null)
    {
        var flight = new FlightRow
        {
            Code = $"TIA{issue}", Repo = "tianwen", RepoPath = "/work/tianwen", Issue = issue, Branch = $"flight/tia{issue}", Title = "Work",
            Worktree = $"/work/tianwen/.claude/worktrees/tia{issue}", Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
            PullRequest = pr, FoldedInto = foldedInto,
        };
        _state.PutFlight(flight);
        return flight;
    }

    private void Legs(string code, params LegState[] states)
    {
        for (var i = 0; i < states.Length; i++)
        {
            _state.PutLeg(new LegRow { Flight = code, Name = $"leg{i + 1}", Order = i + 1, Goal = "g", DoneWhen = "d", State = states[i] });
        }
    }

    private void ClosedBy(int issue, params int[] prs) =>
        _github.IssueClosures[issue] = new IssueClosure(true, "COMPLETED", [.. prs.Select(n => new IssueCloser("SharpAstro", "tianwen", n))]);

    private Task Sweep(int[] open, int[]? openPrs = null) =>
        ClosedIssueHold.SweepAsync(_state, _github, TimeProvider.System, "/work/tianwen", _state.Flights(), open, openPrs ?? [], Ct);

    private FlightRow F(string code) => _state.Flights().Single(f => f.Code == code);

    private CardRow[] Cards(string code) => [.. _state.Cards(openOnly: false).Where(c => c.Kind == ClosedIssueHold.Kind && c.Subject == Verbs.FlightTarget(code))];

    // #2167: a flight that waits for a PR, or saw it merge, whose issue that PR closed: its nothing-to-plan card says so, so there is no second card.
    private void WaitsForPr(string code, int pr, string? mergedAs)
    {
        _state.UpdateFlight(code, f => f with
        {
            PlannerAsks = new PlannerQuestion
            {
                Session = "none", Question = "the fix is in a PR", At = DateTimeOffset.UnixEpoch, NothingToPlan = true,
                FixPr = new FixPrWait { Number = pr, Since = DateTimeOffset.UnixEpoch, MergedAs = mergedAs },
            },
        });
        if (mergedAs is not null)
        {
            _state.RaiseCard(CardBin.Ring, LegCommander.NothingToPlanKind, Verbs.FlightTarget(code), "nothing to plan", "d", []);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc1234")]
    public async Task TheAwaitedPrClosingTheIssueHoldsNothing(string? mergedAs)
    {
        Fly(7);
        WaitsForPr("TIA7", 1404, mergedAs);
        ClosedBy(7, 1404);

        await Sweep([1]);

        F("TIA7").OnHold.ShouldBeNull();
        Cards("TIA7").ShouldBeEmpty();
        _state.Cards(openOnly: true).Count(c => c.Subject == Verbs.FlightTarget("TIA7")).ShouldBe(mergedAs is null ? 0 : 1);
    }

    [Fact]
    public async Task AnotherCloserHoldsAWaitingFlightAsBefore()
    {
        Fly(7);
        WaitsForPr("TIA7", 1404, null);
        ClosedBy(7, 99);

        await Sweep([1]);

        F("TIA7").OnHold.ShouldNotBeNull();
        Cards("TIA7").ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFlightWhoseIssueAnotherPrClosedIsHeldWithItsPlanCardClosedAndOneCardNamingThePr()
    {
        Fly(7);
        Legs("TIA7", LegState.Planned, LegState.Planned);
        _state.RaiseCard(CardBin.Ring, LegCommander.PlannedKind, Verbs.FlightTarget("TIA7"), "TIA7: 2 legs planned", "press Start leg1 yourself", []);
        ClosedBy(7, 1404);

        await Sweep([1, 2]);

        var hold = F("TIA7").OnHold.ShouldNotBeNull();
        (hold.By, hold.Reason).ShouldBe((ClosedIssueHold.By, "its issue #7 was closed by #1404"));
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegCommander.PlannedKind);
        var card = Cards("TIA7").ShouldHaveSingleItem();
        (card.Kind, card.Bin, card.State, card.Title).ShouldBe((ClosedIssueHold.Kind, CardBin.ForYou, CardState.Open, "TIA7 is held: its issue #7 was closed by #1404"));
        _state.Cards(openOnly: false).ShouldContain(c => c.Kind == LegCommander.OnHoldKind && c.Bin == CardBin.Handled && c.Title == "TIA7 is on hold by the node: its issue #7 was closed by #1404");
        card.Detail.ShouldNotBeNull().ShouldContain("not by a PR of TIA7's");
        card.Choices.Select(c => (c.Label, c.Verb, c.Target)).ShouldBe([
            ("Withdraw TIA7", Verbs.WithdrawFlight, Verbs.FlightTarget("TIA7")),
            ("Keep TIA7 flying", Verbs.Unground, Verbs.FlightTarget("TIA7")),
        ]);

        // The next pass finds it held with its card open: nothing is read or raised again.
        await Sweep([1, 2]);

        _github.IssueClosureReads.ShouldBe(1);
        Cards("TIA7").ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFlightWithWorkOfItsOwnIsOfferedOnlyToKeepFlyingAndANoPrClosingSaysByHand()
    {
        Fly(8, pr: 80);
        Legs("TIA8", LegState.Done, LegState.Planned);
        _github.IssueClosures[8] = new IssueClosure(true, "NOT_PLANNED", []);

        await Sweep([1], openPrs: [80]);

        F("TIA8").OnHold.ShouldNotBeNull().Reason.ShouldBe("its issue #8 was closed by hand");
        var card = Cards("TIA8").ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("as not planned");
        card.Detail.ShouldContain("PR #80");
        card.Detail.ShouldContain("withdrawing it is refused");
        card.Choices.Select(c => c.Verb).ShouldBe([Verbs.Unground]);
    }

    [Fact]
    public async Task AnOpenIssueAFlightsOwnClosingAMergedOwnPrAFoldedFlightAndAListAtItsLimitAreLeftAlone()
    {
        Fly(3);
        Fly(4, pr: 40);
        ClosedBy(4, 40);
        Fly(5, pr: 50);
        ClosedBy(5, 50);
        Fly(6, foldedInto: "TIA3");
        ClosedBy(6, 1404);

        // TIA3's issue is open; TIA4's own (open) PR closed its issue; TIA5's PR is not open (merged: its landing's business); TIA6 is folded.
        await Sweep([1, 3], openPrs: [40]);

        _state.Flights().ShouldAllBe(f => f.OnHold == null);
        _state.Cards(openOnly: false).ShouldNotContain(c => c.Kind == ClosedIssueHold.Kind);
        _github.IssueClosureReads.ShouldBe(1, "only TIA4's issue is read: the others are settled from the lists");

        // A list as long as the read's limit may leave open issues out: nothing is concluded from it.
        Fly(9);
        ClosedBy(9, 1404);
        await Sweep([.. Enumerable.Range(1000, ClosedIssueHold.ReadLimit)], openPrs: [40]);
        F("TIA9").OnHold.ShouldBeNull();
    }

    [Fact]
    public async Task KeptFlyingByLiftingTheHoldIsNotUndoneByTheNextSweep()
    {
        Fly(7);
        ClosedBy(7, 1404);
        await Sweep([1]);
        F("TIA7").OnHold.ShouldNotBeNull();

        // The person lifts the hold (unground) without pressing the card: the card closes as kept, and no later pass holds it again.
        _state.UpdateFlight("TIA7", f => f with { OnHold = null });
        await Sweep([1]);
        await Sweep([1]);

        F("TIA7").OnHold.ShouldBeNull();
        var card = Cards("TIA7").ShouldHaveSingleItem();
        card.State.ShouldNotBe(CardState.Open);
        card.Outcome.ShouldNotBeNull().ShouldContain("kept flying");
        _github.IssueClosureReads.ShouldBe(1);
    }

    [Fact]
    public async Task AReopenedIssueLiftsTheNodesHoldAndClosesTheCardAndACloseAfterItHoldsAgain()
    {
        Fly(7);
        ClosedBy(7, 1404);
        await Sweep([1]);

        _github.IssueClosures[7] = new IssueClosure(false, null, []);
        await Sweep([1, 7]);

        F("TIA7").OnHold.ShouldBeNull();
        // #1940: the lifted hold's end is stamped.
        F("TIA7").OffHoldAt.ShouldNotBeNull().ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        Cards("TIA7").ShouldHaveSingleItem().Outcome.ShouldNotBeNull().ShouldStartWith(ClosedIssueHold.Reopened);

        // Closed again: a card closed on a reopen does not count as dealt with.
        ClosedBy(7, 1404);
        await Sweep([1]);
        F("TIA7").OnHold.ShouldNotBeNull();
        Cards("TIA7").Count(c => c.State == CardState.Open).ShouldBe(1);
    }

    [Fact]
    public async Task AnIssueThatOnlyTheListShowsOpenLiftsNoHold()
    {
        Fly(7);
        ClosedBy(7, 1404);
        await Sweep([1]);

        // The list may be another node's read: asked itself, GitHub says that the issue is closed, and then nothing at all.
        await Sweep([1, 7]);
        _github.IssueClosures.TryRemove(7, out _).ShouldBeTrue();
        await Sweep([1, 7]);

        F("TIA7").OnHold.ShouldNotBeNull().By.ShouldBe(ClosedIssueHold.By);
        Cards("TIA7").ShouldHaveSingleItem().State.ShouldBe(CardState.Open);
        _github.IssueClosureReads.ShouldBe(3, "one read of the issue a pass, and one that found it closed");
    }

    [Fact]
    public async Task AnotherHoldIsNeverLiftedByAReopenAndAHeldFlightIsNotReadUntilItsHoldLifts()
    {
        Fly(7);
        ClosedBy(7, 1404);
        _state.UpdateFlight("TIA7", f => f with { OnHold = new FlightOnHold { Reason = "waiting for the release", Since = DateTimeOffset.UtcNow, By = "seb" } });

        await Sweep([1]);
        await Sweep([1, 7]);

        F("TIA7").OnHold.ShouldNotBeNull().By.ShouldBe("seb");
        Cards("TIA7").ShouldBeEmpty();
        _github.IssueClosureReads.ShouldBe(0);
    }

    [Fact]
    public void GhsAnswerIsReadWithEveryClosingPrAndItsRepo()
    {
        // pilot #1403 as gh 2.97 answered it on 2026-12-01.
        const string json = """
            {"closedByPullRequestsReferences":[{"id":"PR_1","number":1404,"repository":{"id":"R_1","name":"pilot","owner":{"id":"O_1","login":"SharpAstro"}},"url":"https://github.com/SharpAstro/pilot/pull/1404"},{"id":"PR_2","number":1476,"repository":{"id":"R_1","name":"pilot","owner":{"id":"O_1","login":"SharpAstro"}},"url":"https://github.com/SharpAstro/pilot/pull/1476"}],"state":"CLOSED","stateReason":"COMPLETED"}
            """;

        var closure = GhCli.ParseIssueClosure(json).ShouldNotBeNull();

        (closure.Closed, closure.Reason).ShouldBe((true, "COMPLETED"));
        closure.ClosedBy.ShouldBe([new IssueCloser("SharpAstro", "pilot", 1404), new IssueCloser("SharpAstro", "pilot", 1476)]);
        GhCli.ParseIssueClosure("""{"closedByPullRequestsReferences":[],"state":"OPEN","stateReason":""}""").ShouldNotBeNull().ShouldBe(new IssueClosure(false, null, []), new ClosureComparer());
    }

    private sealed class ClosureComparer : IEqualityComparer<IssueClosure>
    {
        public bool Equals(IssueClosure? x, IssueClosure? y) => x is not null && y is not null && x.Closed == y.Closed && x.Reason == y.Reason && x.ClosedBy.SequenceEqual(y.ClosedBy);

        public int GetHashCode(IssueClosure obj) => HashCode.Combine(obj.Closed, obj.Reason, obj.ClosedBy.Count);
    }
}
