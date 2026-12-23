using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A PR review's design question that no single option reaches the criteria for gets one fresh second read before it rings (pilot #1855): the
/// first review holds it, the sweep starts a reviewer briefed to settle it once the first has ended, and the question rings only if it is still
/// open after that read. The second read is not a fix round.
/// </summary>
/// <remarks>Slow: a decided question starts a fixer in a real clone and worktree.</remarks>
[Trait("Category", "Slow")]
public sealed class DesignSecondReadTests : PrFixTestsBase
{
    private const string Pr7 = "acme/widget#7";

    private const string Defect = "README.md:2 the greeting is misspelt";

    private CardRow? OpenDesign() => _state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == PrReviews.DesignKind);

    private WorkerStart[] Reviewers => [.. _workers.Started.Where(s => !s.Name.Contains("-fix-"))];

    [Fact]
    public async Task AFirstReviewWhoseQuestionNoOptionReachesRingsNothingAndStartsNoFixer()
    {
        var row = await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        row.DesignReads.ShouldBe(1);
        OpenDesign().ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind || c.Kind == PrReviews.NoFixerKind);
        Fixers.ShouldBeEmpty();
        _state.Decisions(kind: DecisionKinds.Design).ShouldBeEmpty();
        _github.IssueComments.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheSweepStartsASecondReviewerOnceTheFirstHasEndedWithABriefNamingTheQuestionItsOptionsAndWhatEachMisses()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        var before = Reviewers.Length;

        await _reviews.SweepAsync(Ct);

        Row.DesignReads.ShouldBe(2);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        Reviewers.Length.ShouldBe(before + 1);
        var brief = Reviewers[^1].Brief;
        brief.ShouldContain("second read");
        brief.ShouldContain("should this be a service at all?");
        brief.ShouldContain("Make it a service");
        brief.ShouldContain("Keep a library");
        brief.ShouldContain("the AC that no new process is added");
        brief.ShouldContain("the sentence of the README that says it runs as a service");
        // The sweep that follows starts no third read.
        await _reviews.SweepAsync(Ct);
        Reviewers.Length.ShouldBe(before + 1);
    }

    [Fact]
    public void TheFirstReviewIsReadBackFromARoundWithBothHeadings()
    {
        var row = new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Url = "u", Base = "main", Head = "4f2c9a01d6e8", ClonePath = "/r", Worktree = "/w", Reviewer = "r",
            State = PrReviewState.Reviewing, StartedAt = DateTimeOffset.UnixEpoch,
            Rounds = [new ReviewRound { Round = 1, Verdict = ReviewState.Changes, Findings = "Two things.\n\n## Blocking\n- README.md:1 wrong\n\n## Not blocking\n- README.md:2 Not blocking. a nit" }],
        };

        var first = PrReviews.AsFirstReview(row);

        first.Verdict.ShouldBe("changes");
        first.Report.ShouldBe("Two things.");
        first.Findings.Select(f => f.ToString()).ShouldBe(["README.md:1 wrong", "README.md:2 Not blocking. a nit"]);
    }

    [Fact]
    public async Task ASecondReadWithOneReachingOptionDecidesItAsTheNodeWithNoRing()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        await SecondRead(Pr7, "changes", DecidableDesign.OneReaches);

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
        Row.DesignAnswer.ShouldBe(DecidableDesign.Answer);
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain(DecidableDesign.Answer);
        var decision = _state.Decisions(kind: DecisionKinds.Design).ShouldHaveSingleItem();
        decision.ByKind.ShouldBe(DecisionByKinds.Node);
        decision.Choice.ShouldBe(DecidableDesign.Answer);
        _github.IssueComments.ShouldHaveSingleItem().Body.ShouldContain("Design decision recorded by the pilot node");
    }

    [Fact]
    public async Task ASecondReadThatNoLongerAsksTheQuestionRingsNothingAndItsVerdictGoesOnAsAnyOther()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        await SecondRead(Pr7, "changes", Defect);

        OpenDesign().ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
        _state.Decisions(kind: DecisionKinds.Design).ShouldBeEmpty();
        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("the greeting is misspelt");
    }

    [Fact]
    public async Task ASecondReadThatLeavesTheQuestionOpenRingsOneDesignCardAndStartsNoFixer()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);

        await SecondRead(Pr7, "changes", DecidableDesign.NoneReaches);

        var card = _state.Cards().Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("It rings because no option reaches the criteria.");
        Fixers.ShouldBeEmpty();
        _state.Decisions(kind: DecisionKinds.Design).ShouldBeEmpty();
        // A sweep after the ring starts no further read and rings no second card.
        await _reviews.SweepAsync(Ct);
        _state.Cards().Count(c => c.Kind == PrReviews.DesignKind).ShouldBe(1);
        Row.DesignReads.ShouldBe(2);
    }

    [Fact]
    public async Task AQuestionTheFirstReviewSettlesByItselfGetsNoSecondRead()
    {
        var row = await FirstRead(Pr7, "changes", DecidableDesign.OneReaches);
        var before = Reviewers.Length;

        await _reviews.SweepAsync(Ct);

        row.DesignReads.ShouldBeNull();
        Row.DesignReads.ShouldBeNull();
        Reviewers.Length.ShouldBe(before);
        Row.DesignAnswer.ShouldBe(DecidableDesign.Answer);
        Fixers.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnUntrackedRepoRingsAsBeforeWithNoSecondRead()
    {
        var row = await FirstRead("acme/gadget#9", "changes", DecidableDesign.NoneReaches);
        var before = Reviewers.Length;

        await _reviews.SweepAsync(Ct);

        row.DesignReads.ShouldBeNull();
        Reviewers.Length.ShouldBe(before);
        Fixers.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == PrReviews.NoFixerKind);
    }

    [Fact]
    public async Task ASecondReadIsNotAFixRoundSoFixRoundAndRoundsAllowedAreUnchangedByIt()
    {
        var first = await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        var rounds = (first.FixRound, first.FixRoundsAllowed);

        await _reviews.SweepAsync(Ct);
        (Row.FixRound, Row.FixRoundsAllowed).ShouldBe(rounds);

        await SecondRead(Pr7, "changes", DecidableDesign.NoneReaches);
        (Row.FixRound, Row.FixRoundsAllowed).ShouldBe(rounds);
    }

    [Fact]
    public async Task TheSecondReadsAnswerTableLeavesOutTheFirstReadsDesignQuestionButKeepsItsDefect()
    {
        await FirstRead(Pr7, "changes", Defect, DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);

        var brief = Reviewers[^1].Brief;
        brief.ShouldContain("R1.1");
        brief.ShouldNotContain("R1.2");

        // The verdict answers only the defect: the question it settles is not an unanswered point.
        var row = Row;
        AnswersOf(row).ShouldContain("R1.1");
        AnswersOf(row).ShouldNotContain("R1.2");
        await GiveVerdict(row, Pr7, "changes", [DecidableDesign.OneReaches]);
        Row.DesignAnswer.ShouldBe(DecidableDesign.Answer);
    }

    [Fact]
    public async Task TheFixerIsToldAnEarlierPointTheSecondReadAnsweredNotAddressedWithItsText()
    {
        await FirstRead(Pr7, "changes", Defect, DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        var row = Row;
        var table = "## Earlier points\n| Point | Answer | Where or reason |\n|---|---|---|\n| R1.1 | not addressed | the typo is still in README.md |\n\n";

        await GiveVerdict(row, Pr7, "changes", [DecidableDesign.OneReaches], table);

        var brief = Fixers.ShouldHaveSingleItem().Brief;
        brief.ShouldContain("the greeting is misspelt");
        brief.ShouldContain("the typo is still in README.md");
        brief.ShouldContain(DecidableDesign.Answer);
    }

    [Fact]
    public async Task ReviewingAgainWhileTheSecondReadRunsKeepsItASecondRead()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        Row.DesignReads.ShouldBe(2);

        // Whether the node refuses a second start or restarts the read, it is still the second read and not a first.
        await Run(Verbs.ReviewPr, Pr7, "controller");

        Row.DesignReads.ShouldBe(2);
        OpenDesign().ShouldBeNull();
    }

    private PrReviews FreshReviews() => new(_state, _workers, _github, _git, new Planes(_git), new RepoCatalog(_state, _options), _options, _clock)
    {
        SelfFinishGrace = TimeSpan.FromMilliseconds(1),
    };

    [Fact]
    public async Task ASecondReadThatCannotStartRingsTheFirstReviewsQuestionOnceSayingItCouldNotStartAndWhy()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        _workers.Fail = new FlightException("claude refused to start the reviewer");

        await _reviews.SweepAsync(Ct);

        var card = _state.Cards().Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain("could not start");
        detail.ShouldContain("claude refused to start the reviewer");
        detail.ShouldContain("should this be a service at all?");
        // One ring only: no card of the admission path's beside it, and a later sweep rings nothing more.
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.WaitingKind);
        Row.DesignReads.ShouldBe(2);
        _workers.Fail = null;
        await _reviews.SweepAsync(Ct);
        _state.Cards().Count(c => c.Kind == PrReviews.DesignKind).ShouldBe(1);
        Reviewers.Length.ShouldBe(1);
    }

    [Fact]
    public async Task ASecondReadWaitingForASlotThatThenFailsRingsTheDesignCardAndNotTheWaitingOne()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        var before = Reviewers.Length;
        // The admission path: the start waited, then fails when the sweep takes it up.
        _reviews.Models = AdmissionHeld.CapOfOne();
        _state.PutSession(AdmissionHeld.Opus("du1-other-worker"));
        await _reviews.SweepAsync(Ct);
        Row.DesignReads.ShouldBe(1);
        Reviewers.Length.ShouldBe(before);
        _reviews.Models = new RoleModels(new NodeSettings());
        _workers.Fail = new FlightException("no more room for sessions");

        await _reviews.SweepAsync(Ct);

        _state.Cards().Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("no more room for sessions");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.WaitingKind && c.Bin == CardBin.ForYou);
        Reviewers.Length.ShouldBe(before);
    }

    [Fact]
    public async Task APrMergedBeforeTheSecondReadStartsClearsItAndRingsNothing()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        _github.Prs[Pr7] = _github.Prs[Pr7] with { State = "MERGED" };

        await _reviews.SweepAsync(Ct);

        Row.DesignReads.ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
        Reviewers.Length.ShouldBe(1);
        Fixers.ShouldBeEmpty();
    }

    [Fact]
    public async Task APrAFlightTookOverBeforeTheSecondReadRingsAsAFlightsPrDoes()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        _state.PutFlight(new FlightRow
        {
            Code = "WID1", Repo = "widget", RepoPath = WidgetClone, Issue = 1, Branch = "feature/seven", Worktree = Path.Combine(_root, "plane-WID1"),
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 7, PullRequestUrl = "https://github.com/acme/widget/pull/7",
        });

        await _reviews.SweepAsync(Ct);

        var card = _state.Cards().Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem();
        card.Title.ShouldContain("WID1's PR");
        Reviewers.Length.ShouldBe(1);
        Row.DesignReads.ShouldBe(2);
    }

    [Fact]
    public async Task AWaitThatPassesByItselfKeepsTheSecondReadDueAndTheNextSweepAsksAgain()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        _github.OnPullRequestRead = _ => throw new RateLimitedException("gh: API rate limit exceeded", null);

        await _reviews.SweepAsync(Ct);

        Row.DesignReads.ShouldBe(1);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
        _github.OnPullRequestRead = _ => throw new FlightException("gh: could not resolve host: api.github.com");
        await _reviews.SweepAsync(Ct);
        Row.DesignReads.ShouldBe(1);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);

        _github.OnPullRequestRead = null;
        await _reviews.SweepAsync(Ct);
        Row.DesignReads.ShouldBe(2);
        Row.State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task ARestartWhileTheSecondReadIsDueStartsItFromTheStoredRowAsASecondRead()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        var before = Reviewers.Length;

        await FreshReviews().SweepAsync(Ct);

        Row.DesignReads.ShouldBe(2);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        Reviewers.Length.ShouldBe(before + 1);
        Reviewers[^1].Brief.ShouldContain("second read");
    }

    [Fact]
    public async Task ARestartWhileTheSecondReadRunsRestartsItAsASecondRead()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        Row.DesignReads.ShouldBe(2);
        var before = Reviewers.Length;

        // The node restarts: its sessions are not in the state any more, so the running reviewer is lost.
        await FreshReviews().SweepAsync(Ct);

        Row.DesignReads.ShouldBe(2);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        Reviewers.Length.ShouldBe(before + 1);
        Reviewers[^1].Brief.ShouldContain("second read");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
    }

    [Fact]
    public async Task ASecondReviewerLostInARestartThatCannotStartAgainRingsTheLostLadderAndReviewAgainStaysASecondRead()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await _reviews.SweepAsync(Ct);
        _workers.Fail = new FlightException("claude would not start");

        await FreshReviews().SweepAsync(Ct);

        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == PrReviews.LostKind);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.DesignKind);
        _workers.Fail = null;
        await Run(Verbs.ReviewPr, Pr7, "controller");

        Row.DesignReads.ShouldBe(2);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        Reviewers[^1].Brief.ShouldContain("second read");
    }

    [Fact]
    public async Task TheRingAfterTwoReviewsNamesBothAndWhatEachSaidTheOptionsMiss()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        await SecondRead(Pr7, "changes", DecidableDesign.NoneReaches.Replace("the AC that no new process is added", "the AC that nothing new runs"));

        var card = _state.Cards().Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem();
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain("Two reviews could not settle this question");
        detail.ShouldContain("misses: the AC that nothing new runs");
        detail.ShouldContain("misses: the AC that no new process is added");
        card.Summary.ShouldNotBeNull().Length.ShouldBeLessThanOrEqualTo(PrReviews.PanelSummaryChars);
    }

    [Fact]
    public async Task PilotStatusNamesADueSecondReadAndARunningOne()
    {
        await FirstRead(Pr7, "changes", DecidableDesign.NoneReaches);
        PrReviewWordsOf(Row).ShouldContain("a second read of its design question is due");
        PrReviews.StatusOf(Row).Description.ShouldContain("second read");

        await _reviews.SweepAsync(Ct);

        PrReviewWordsOf(Row).ShouldContain("the second read of its design question");
    }

    private static string PrReviewWordsOf(PrReviewRow row) => Pilot.Commands.PilotCommand.Status(new SnapshotEvent
    {
        Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Notes = [], Cards = [], Sessions = [], PrReviews = [row],
    });
}
