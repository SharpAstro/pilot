using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1831 (tianwen #2755): a point of the follow-up issue that a later round of the filing flight found made is ticked there with its row, the
/// issue closes once no line is left, and the flight on it is withdrawn, so it never flies with nothing to do. In-memory node, fake GitHub, FakeRepoGit.
/// </summary>
public sealed class FollowUpSettleTests : ReviewTestsBase
{
    private const string FirstReport =
        "## Blocking\n- A is wrong in Parser.cs:10\n- B is missing a guard in Parser.cs:15\n\n## Not blocking\n- C is a nit in Lexer.cs:3\n- D renames Parser.cs:20, a wider change\n";

    private const string Head = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n| R1.2 | addressed | fix.txt:1 |\n";

    private const string One = "| R1.3 | addressed | fix.txt:1 |\n| R1.4 | deferred: larger than the flight | the rename touches every caller |\n";

    private const string Two = "| R1.3 | deferred: larger than the flight | the lexer wants a rewrite |\n| R1.4 | deferred: larger than the flight | the rename touches every caller |\n";

    // The flight is on issue 40, so the first follow-up issue the fake makes (number 1) is no issue of any flight.
    private async Task<string> PassedWith(string rows)
    {
        var flight = await NewFlight("40", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", FirstReport)).Error.ShouldBeNull();
        await FixRound(flight.Code, "fix.txt", "Parser.cs");
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Head + rows)).Error.ShouldBeNull();
        return flight.Code;
    }

    // A later round of the same flight: its table answers the earlier points as the reviewer would.
    private void LaterRound(string code, string answers)
    {
        var table = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n" + answers;
        _state.UpdateFlight(code, f => f with
        {
            ReviewRounds = [.. f.ReviewRounds.ShouldNotBeNull(), new ReviewRound { Round = 3, Verdict = ReviewState.Passed, Findings = table, Answers = [.. ReviewPoints.ParseAnswers(table).Select(ReviewPoints.ToStored)] }],
        });
    }

    private Task<CommandResult> Merge(string code) => Run(Verbs.Merge, Verbs.FlightTarget(code), "controller", _github.PrOrThrow.Head);

    [Fact]
    public async Task ARoundThatSettlesTheOnlyPointTicksItClosesTheIssueWithdrawsTheFlightAndMerges()
    {
        var code = await PassedWith(One);
        var issue = F(code).FollowUpIssue.ShouldNotBeNull();
        var onIssue = F(code).FollowUpFlight.ShouldNotBeNull();
        LaterRound(code, "| R1.4 | addressed | Parser.cs:20 |\n");

        (await Merge(code)).Error.ShouldBeNull();

        var body = _github.IssueBodies[issue];
        body.ShouldContain($"- [x] `{code}:R1.4`");
        body.ShouldContain($"| {code}:R1.4 | addressed | Parser.cs:20 (round 3) |");
        var closed = _github.ClosedIssues.ShouldHaveSingleItem();
        closed.Number.ShouldBe(issue);
        closed.Comment.ShouldContain($"| {code}:R1.4 | addressed | Parser.cs:20 (round 3) |");
        _state.Flights().ShouldNotContain(f => f.Code == onIssue);
        F(code).FollowUpIssue.ShouldBeNull();
        F(code).FollowUpFlight.ShouldBeNull();
        F(code).FollowUpPoints.ShouldBe(["R1.4"]);
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARoundThatSettlesOneOfTwoPointsTicksOnlyItAndLeavesTheIssueAndTheFlight()
    {
        var code = await PassedWith(Two);
        var issue = F(code).FollowUpIssue.ShouldNotBeNull();
        var onIssue = F(code).FollowUpFlight.ShouldNotBeNull();
        LaterRound(code, "| R1.3 | addressed | Lexer.cs:3 |\n| R1.4 | deferred: larger than the flight | the rename touches every caller |\n");

        (await Merge(code)).Error.ShouldBeNull();

        var body = _github.IssueBodies[issue];
        body.ShouldContain($"- [x] `{code}:R1.3`");
        body.ShouldContain($"- [ ] `{code}:R1.4`");
        body.ShouldContain($"| {code}:R1.3 | addressed | Lexer.cs:3 (round 3) |");
        body.ShouldNotContain($"| {code}:R1.4 | addressed");
        _github.ClosedIssues.ShouldBeEmpty();
        _state.Flights().ShouldContain(f => f.Code == onIssue);
        F(code).FollowUpIssue.ShouldBe(issue);
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFollowUpFlightWithAPrIsKeptHeldWithOneCardAndTheMergeGoesOn()
    {
        var code = await PassedWith(One);
        var issue = F(code).FollowUpIssue.ShouldNotBeNull();
        var onIssue = F(code).FollowUpFlight.ShouldNotBeNull();
        _state.UpdateFlight(onIssue, f => f with { PullRequest = 999 });
        LaterRound(code, "| R1.4 | addressed | Parser.cs:20 |\n");

        (await Merge(code)).Error.ShouldBeNull();

        _github.ClosedIssues.ShouldHaveSingleItem().Number.ShouldBe(issue);
        var kept = _state.Flights().Single(f => f.Code == onIssue);
        kept.OnHold.ShouldNotBeNull();
        var card = _state.Cards().Where(c => c.Kind == ClosedIssueHold.Kind).ShouldHaveSingleItem();
        card.Subject.ShouldBe(Verbs.FlightTarget(onIssue));
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain(code);
        detail.ShouldContain($"{code}:R1.4");
        detail.ShouldContain("PR #999");
        _github.Merged.ShouldHaveSingleItem();

        // The closed-issue sweep finds that card as its own and raises no second one for the same closing.
        await ClosedIssueHold.SweepAsync(_state, _github, TimeProvider.System, F(code).RepoPath, [kept], [], [], Ct);
        _state.Cards().Count(c => c.Kind == ClosedIssueHold.Kind).ShouldBe(1);
    }

    [Fact]
    public async Task ABodyEditGitHubRefusesHoldsTheMergeAndTheNextOneTicksAndClosesOnce()
    {
        var code = await PassedWith(One);
        var issue = F(code).FollowUpIssue.ShouldNotBeNull();
        LaterRound(code, "| R1.4 | addressed | Parser.cs:20 |\n");
        _github.EditIssueBodyFails = "gh could not reach GitHub";

        var held = await Merge(code);

        held.Error.ShouldNotBeNull().ShouldContain("gh could not reach GitHub");
        _github.Merged.ShouldBeEmpty();
        _github.ClosedIssues.ShouldBeEmpty();
        F(code).FollowUpIssue.ShouldBe(issue);

        _github.EditIssueBodyFails = null;
        (await Merge(code)).Error.ShouldBeNull();
        _github.IssueBodies[issue].ShouldContain($"- [x] `{code}:R1.4`");
        _github.ClosedIssues.ShouldHaveSingleItem().Number.ShouldBe(issue);
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ACloseGitHubRefusesIsRetriedWithoutTickingOrRowingAgain()
    {
        var code = await PassedWith(One);
        var issue = F(code).FollowUpIssue.ShouldNotBeNull();
        LaterRound(code, "| R1.4 | addressed | Parser.cs:20 |\n");
        _github.CloseIssueFails = "gh could not reach GitHub";

        (await Merge(code)).Error.ShouldNotBeNull().ShouldContain("gh could not reach GitHub");
        var once = _github.IssueBodies[issue];
        once.ShouldContain($"- [x] `{code}:R1.4`");
        _github.Merged.ShouldBeEmpty();

        _github.CloseIssueFails = null;
        (await Merge(code)).Error.ShouldBeNull();

        _github.IssueBodies[issue].ShouldBe(once);
        _github.ClosedIssues.ShouldHaveSingleItem().Comment.ShouldContain($"| {code}:R1.4 | addressed | Parser.cs:20 (round 3) |");
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public void AnAddressedAnswerWithAWhereNotWorkAndNodesOwnSettleAKey()
    {
        ReviewRound Round(int n, params ReviewPointAnswer[] answers) => new() { Round = n, Verdict = ReviewState.Passed, Findings = "", Answers = answers };
        var rounds = new[]
        {
            Round(2, new("R1.1", "deferred", "later") { Reason = "larger than the flight" }, new("R1.2", "addressed", "Parser.cs:3"), new("R1.3", "addressed", "fixed it"), new("L2.1", "addressed", "Other.cs:5"), new("R1.5", "node's own", "")),
            Round(3, new("R1.2", "not addressed", ""), new("R1.4", "not work", "a question")),
        };

        ReviewFollowUp.SettledKeys(rounds, ["R1.1", "R1.2", "R1.3", "R1.4", "R1.5", "L2.1", "R9.9"]).Select(s => (s.Key, s.Round, s.Answer))
            .ShouldBe([("R1.4", 3, "not work"), ("R1.5", 2, "node's own"), ("L2.1", 2, "addressed")], ignoreOrder: true);
    }

    [Fact]
    public async Task ARoundThatFindsTheOnlyPointNotWorkTicksItClosesTheIssueWithdrawsTheFlightAndMerges()
    {
        var code = await PassedWith(One);
        var issue = F(code).FollowUpIssue.ShouldNotBeNull();
        var onIssue = F(code).FollowUpFlight.ShouldNotBeNull();
        LaterRound(code, "| R1.4 | not work | it was a question |\n");

        (await Merge(code)).Error.ShouldBeNull();

        _github.IssueBodies[issue].ShouldContain($"- [x] `{code}:R1.4`");
        _github.IssueBodies[issue].ShouldContain($"| {code}:R1.4 | not work | it was a question (round 3) |");
        _github.ClosedIssues.ShouldHaveSingleItem().Comment.ShouldContain($"| {code}:R1.4 | not work | it was a question (round 3) |");
        _state.Flights().ShouldNotContain(f => f.Code == onIssue);
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APointLeftAfterTheNodeClosedTheIssueGoesIntoANewIssueWithItsOwnFlight()
    {
        var code = await PassedWith(One);
        var first = F(code).FollowUpIssue.ShouldNotBeNull();
        var firstFlight = F(code).FollowUpFlight.ShouldNotBeNull();
        LaterRound(code, "| R1.4 | addressed | Parser.cs:20 |\n");
        var before = F(code).State;
        (await Merge(code)).Error.ShouldBeNull();
        var closedBody = _github.IssueBodies[first];
        F(code).FollowUpIssue.ShouldBeNull();

        // The fake lands the flight at the first merge; put it back so the next merge call plays a still-later round.
        _state.UpdateFlight(code, f => f with
        {
            State = before,
            ReviewRounds = [.. f.ReviewRounds.ShouldNotBeNull(), new ReviewRound { Round = 4, Verdict = ReviewState.Passed, Findings = "x", LeftPoints = ["Other.cs:5 is slow"] }],
        });
        (await Merge(code)).Error.ShouldBeNull();

        var row = F(code);
        var second = row.FollowUpIssue.ShouldNotBeNull();
        second.ShouldNotBe(first);
        row.FollowUpFlight.ShouldNotBeNull().ShouldNotBe(firstFlight);
        _github.IssueBodies[first].ShouldBe(closedBody);
        row.FollowUpPoints.ShouldBe(["R1.4", "L4.1"]);
    }
}
