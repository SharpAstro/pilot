using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #2220: a card about something that failed (a fixer, a review, a push, a merge queue, a refused script) is held while the same thing is
/// tried again, and shown when that has failed too or nothing tries any more. Rows and sessions are put in the store, the node's clock and git are the base's fakes: no process.
/// </summary>
public sealed class CardRetriesTests : PrFixTestsBase
{
    private const string Subject = "pr/acme/widget#7";
    private const string FixerJob = "feed0001";

    public CardRetriesTests() => _state.Retries = new CardRetries(_state, _reviews);

    public static TheoryData<string, string> FixerCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var kind in new[] { PrReviews.FixFailedKind, PrReviews.FixEndedKind, PrReviews.FixHeadMovedKind, PrReviews.PushedUnreviewedKind,
            PrReviews.FixerWorkHeldKind, PrReviews.QueueDroppedKind, PrReviews.QueueRefusedKind })
        {
            foreach (var reason in new[] { "fixer works", "saved for a restart", "review runs", "waits for a slot" })
            {
                cases.Add(kind, reason);
            }
        }
        return cases;
    }

    public static TheoryData<string, string> ReviewCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var kind in new[] { PrReviews.LostKind, PrReviews.WaitingKind, LegWatch.ReviewStalled })
        {
            foreach (var reason in new[] { "fixer works", "waits for a slot" })
            {
                cases.Add(kind, reason);
            }
        }
        cases.Add(PrReviews.LostKind, "review runs");
        cases.Add(PrReviews.WaitingKind, "review runs");
        return cases;
    }

    [Theory]
    [MemberData(nameof(FixerCases))]
    [MemberData(nameof(ReviewCases))]
    public async Task ACardIsHeldWhileItIsTriedAgainAndShownOnceThatIsOver(string kind, string reason)
    {
        PutRow();
        await Try(reason);

        var card = Raise(kind, CardBin.ForYou);
        var again = Raise(kind, CardBin.ForYou);

        again.Id.ShouldBe(card.Id);
        ShouldBeHeld(card);
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeHeld(card);

        await Over(reason);
        await Settler().LookAsync(slow: false, Ct);

        // A queued review that is admitted closes its own "did not start" card, a stall card and a refused queueing one ("a fresh review started"), and the start failing
        // raises the "did not start" card: one card either way.
        var replaced = reason == "waits for a slot" && kind is PrReviews.WaitingKind or LegWatch.ReviewStalled or PrReviews.QueueRefusedKind;
        var shownKind = replaced ? PrReviews.WaitingKind : kind;
        var shown = _state.Cards(openOnly: true).Where(c => c.Kind == shownKind && c.Held is null && c.Bin != CardBin.Handled).ShouldHaveSingleItem();
        shown.Bin.ShouldBe(CardBin.ForYou);
        if (!replaced)
        {
            shown.Id.ShouldBe(card.Id);
            shown.Detail.ShouldNotBeNull().ShouldContain("Shown now: nothing tries it any more.");
        }
    }

    [Theory]
    [InlineData(PrReviews.FixFailedKind)]
    [InlineData(PrReviews.LostKind)]
    [InlineData(PrReviews.WaitingKind)]
    public void WithNothingTryingTheCardIsShownAtOnce(string kind)
    {
        PutRow();

        var card = Raise(kind, CardBin.ForYou);

        card.Held.ShouldBeNull();
        card.Bin.ShouldBe(CardBin.ForYou);
    }

    [Fact]
    public async Task AStallCardIsNotHeldByTheStalledReviewButIsByANewerOne()
    {
        PutRow(PrReviewState.Reviewing);

        var card = Raise(LegWatch.ReviewStalled, CardBin.ForYou);
        card.Held.ShouldBeNull();

        // Another is raised on a PR that has a fixer: held, and the stalled review's own run does not keep it.
        _state.CloseCard(card.Id, "handled", "node");
        _state.PutSession(Fixer(SessionState.Working));
        var held = Raise(LegWatch.ReviewStalled, CardBin.ForYou);
        ShouldBeHeld(held);
        _state.PutSession(Fixer(SessionState.Ended));
        await Settler().LookAsync(slow: false, Ct);
        _state.FindCard(held.Id).ShouldNotBeNull().Held.ShouldBeNull();
    }

    [Theory]
    [InlineData(PrReviews.FixHeadMovedKind, "approve")]
    [InlineData(PrReviews.PushedUnreviewedKind, "approve")]
    [InlineData(PrReviews.LostKind, "approve")]
    [InlineData(PrReviews.WaitingKind, "approve")]
    [InlineData(PrReviews.FixFailedKind, "approve")]
    [InlineData(PrReviews.FixEndedKind, "approve")]
    [InlineData(PrReviews.FixHeadMovedKind, "comment")]
    [InlineData(PrReviews.PushedUnreviewedKind, "comment")]
    [InlineData(PrReviews.LostKind, "comment")]
    [InlineData(PrReviews.WaitingKind, "comment")]
    [InlineData(PrReviews.FixFailedKind, "comment")]
    [InlineData(PrReviews.FixEndedKind, "comment")]
    public async Task AVerdictSinceTheCardClosesAHeldOneWithOneHandledLine(string kind, string verdict)
    {
        _clock.Freeze();
        PutRow(PrReviewState.Reviewing);
        _state.PutSession(Fixer(SessionState.Working));
        var card = Raise(kind, CardBin.ForYou);
        ShouldBeHeld(card);

        _clock.Advance(TimeSpan.FromMinutes(5));
        PutRow(PrReviewState.Reviewed, finished: _clock.GetUtcNow(), verdict: verdict);
        await Settler().LookAsync(slow: false, Ct);

        var closed = _state.FindCard(card.Id).ShouldNotBeNull();
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldContain($"gave its verdict ({verdict})");
        ListedHandled().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain(card.Id);
    }

    [Theory]
    [InlineData(PrReviews.FixFailedKind)]
    [InlineData(PrReviews.FixEndedKind)]
    public async Task AChangesVerdictDoesNotSettleAFixersFailure(string kind)
    {
        _clock.Freeze();
        PutRow(PrReviewState.Reviewing);
        var card = Raise(kind, CardBin.ForYou);
        ShouldBeHeld(card);

        _clock.Advance(TimeSpan.FromMinutes(5));
        PutRow(PrReviewState.Reviewed, finished: _clock.GetUtcNow(), verdict: "changes");
        await Settler().LookAsync(slow: false, Ct);

        _state.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task ANewerReviewClosesAHeldFixerCardWithOneHandledLine()
    {
        PutRow();
        _state.PutPrReview(Row with { FixerDue = true });
        var card = Raise(PrReviews.FixFailedKind, CardBin.ForYou);
        ShouldBeHeld(card);

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        _state.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Closed);
        ListedHandled().Where(c => c.Kind == StaleCards.HandledKind).ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain(card.Id);
    }

    [Fact]
    public async Task ShownAgainACardSaysOnlyTheLatestReason()
    {
        WireLegs();
        PutFlight("leg sent round");
        var card = RaiseFlight(PrChecks.QueueDropped);
        PutFlight("nothing");
        await Settler().LookAsync(slow: false, Ct);
        PutFlight("armed");
        await Settler().LookAsync(slow: false, Ct);
        PutFlight("nothing");
        await Settler().LookAsync(slow: false, Ct);

        var detail = _state.FindCard(card.Id).ShouldNotBeNull().Detail.ShouldNotBeNull();
        detail.ShouldBe("Shown now: nothing tries it any more.\n\nwhat happened");
    }

    [Theory]
    [InlineData(" M src/Program.cs\n", "", false, true)]
    [InlineData("", "abc1234 the fix\n", false, true)]
    [InlineData("", "", true, true)]
    [InlineData("", "", false, false)]
    public async Task TheSweepClosesAnUnpushedCardOnlyWhenGitReadTheFolderAndItHoldsNothing(string status, string log, bool fails, bool kept)
    {
        var git = new AnsweringGit(args => fails ? new GitRun(128, "", "fatal: bad index")
            : new GitRun(0, args[0] == "status" ? status : args[0] == "log" ? log : "", ""));
        var reviews = ReviewsOn(git);
        PutRowWithFixWorktree();
        var card = _state.RaiseCard(CardBin.ForYou, PrReviews.FixEndedKind, Subject, "the fixer ended on #7", "what happened", unpushed: true);
        ShouldBeHeld(card);

        await reviews.ReadUnpushedCardsAsync(Ct);
        await Settler().LookAsync(slow: false, Ct);

        var now = _state.FindCard(card.Id).ShouldNotBeNull();
        now.State.ShouldBe(kept ? CardState.Open : CardState.Closed);
        if (kept)
        {
            now.Held.ShouldBeNull();
        }
        ListedHandled().Count.ShouldBe(kept ? 0 : 1);
    }

    [Fact]
    public async Task ACardAboutCommitsBeingPushedIsHeldUntilThePushIsOver()
    {
        CardRow? raised = null;
        CardRow? duringThePush = null;
        PrReviews? reviews = null;
        var git = new AnsweringGit(args =>
        {
            switch (args[0])
            {
                case "push":
                    _state.Retries = new CardRetries(_state, reviews.ShouldNotBeNull());
                    raised = Raise(PrReviews.FixFailedKind, CardBin.ForYou);
                    // Only kept here: RunAsync turns an exception in this fake, a failed assertion too, into a failed result.
                    duringThePush = _state.FindCard(raised.Id);
                    return new GitRun(1, "", "refused");
                case "log":
                    return new GitRun(0, "abc1234 the fix\n", "");
                default:
                    return new GitRun(0, "", "");
            }
        });
        reviews = ReviewsOn(git);
        PutRowWithFixWorktree();

        var result = await reviews.RunAsync(new CommandRequest { Verb = Verbs.PushFix, Target = Subject, Who = "person" }, Ct);

        result.Ok.ShouldBeFalse();
        var card = raised.ShouldNotBeNull();
        var held = duringThePush.ShouldNotBeNull();
        held.Bin.ShouldBe(CardBin.Handled);
        held.Held.ShouldNotBeNull().Why.ShouldBe("its commits are being pushed");
        await Settler().LookAsync(slow: false, Ct);
        _state.FindCard(card.Id).ShouldNotBeNull().Held.ShouldBeNull();
    }

    [Fact]
    public async Task AHeldCardSurvivesANodeRestart()
    {
        PutRow();
        _state.PutSession(Fixer(SessionState.Working));
        var card = Raise(PrReviews.FixEndedKind, CardBin.ForYou);
        ShouldBeHeld(card);

        var restarted = new NodeState(_journal, _clock);
        var reviews = new PrReviews(restarted, _workers, _github, _git, new Planes(_git), new RepoCatalog(restarted, _options), _options, _clock);
        restarted.Retries = new CardRetries(restarted, reviews);
        restarted.FindCard(card.Id).ShouldNotBeNull().Held.ShouldNotBeNull().By.ShouldBe(CardHeld.Retry);
        var settler = Settler(restarted);
        await settler.LookAsync(slow: false, Ct);
        restarted.FindCard(card.Id).ShouldNotBeNull().Held.ShouldNotBeNull();

        restarted.PutSession(Fixer(SessionState.Ended));
        await settler.LookAsync(slow: false, Ct);

        restarted.FindCard(card.Id).ShouldNotBeNull().Held.ShouldBeNull();
    }

    [Fact]
    public async Task ACardHeldSixHoursIsShownAndSaysWhatItStillWaitsFor()
    {
        _clock.Freeze();
        PutRow();
        _state.PutSession(Fixer(SessionState.Working));
        var card = Raise(PrReviews.FixFailedKind, CardBin.ForYou);
        var settler = Settler();

        _clock.Advance(PrReviews.WaitEscalateAfter - TimeSpan.FromMinutes(1));
        await settler.LookAsync(slow: false, Ct);
        ShouldBeHeld(card);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await settler.LookAsync(slow: false, Ct);

        var shown = _state.FindCard(card.Id).ShouldNotBeNull();
        shown.Held.ShouldBeNull();
        shown.Detail.ShouldNotBeNull().ShouldContain("held 6 hours, and still: a fixer works on the PR");
    }

    [Fact]
    public async Task ACardTheNodeWouldPressIsHeldUntilThePressHasLooked()
    {
        PutRow();
        var whyNoFixer = "a fix round is held";
        var press = new NodePress(_state, (command, _) => Task.FromResult(new CommandResult { Ok = false, Error = "refused", Who = "node", Verb = Verbs.Answer, Target = Subject, Seq = 1 }), _clock)
        {
            WhyNoFixer = (_, _) => Task.FromResult<string?>(whyNoFixer),
        };
        _state.NodePresses = press.WouldPress;
        _state.NodeLooked = press.Looked;

        var card = Raise(PrReviews.FixEndedKind, CardBin.ForYou, fixIt: true);
        ShouldBeHeld(card);
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeHeld(card);

        // The rule turns it down: the card is the person's.
        await press.PressAsync(Ct);
        await Settler().LookAsync(slow: false, Ct);

        _state.FindCard(card.Id).ShouldNotBeNull().Held.ShouldBeNull();
    }

    [Fact]
    public async Task ARefusedPressShowsTheCard()
    {
        PutRow();
        var press = new NodePress(_state, (_, _) => Task.FromResult(new CommandResult { Ok = false, Error = "refused", Who = "node", Verb = Verbs.Answer, Target = Subject, Seq = 1 }), _clock)
        {
            WhyNoFixer = (_, _) => Task.FromResult<string?>(null),
        };
        _state.NodePresses = press.WouldPress;
        _state.NodeLooked = press.Looked;
        var card = Raise(PrReviews.FixEndedKind, CardBin.ForYou, fixIt: true);
        ShouldBeHeld(card);

        await press.PressAsync(Ct);
        await Settler().LookAsync(slow: false, Ct);

        _state.FindCard(card.Id).ShouldNotBeNull().Held.ShouldBeNull();
    }

    [Fact]
    public async Task ANodeThatCountsRepeatsCountsAHeldCardByTheBinItWasRaisedFor()
    {
        PutRow();
        _state.PutSession(Fixer(SessionState.Working));
        var first = Raise(PrReviews.FixEndedKind, CardBin.ForYou);
        _state.CloseCard(first.Id, "handled", "node");
        var second = Raise(PrReviews.FixEndedKind, CardBin.ForYou);
        ShouldBeHeld(second);

        new RepeatDetector(_state, new FailureLedger(), _clock).IsSecondOccurrence(second.Kind, second.Subject, second).ShouldBeTrue();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task APrThatFixerAlreadyWorksOnGivesNoFailedCard()
    {
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        var row = Row;
        (await Run(Verbs.PrVerdict, "acme/widget#7", row.Reviewer, "changes", "Two things are wrong.", "README.md:1 no")).Error.ShouldBeNull();
        _state.PutSession(Session(Row.Fixer.ShouldNotBeNull(), SessionState.Working, Row.FixerJob.ShouldNotBeNull()));

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("fixing it already");

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixFailedKind);
    }

    [Fact]
    public async Task AFixerThatStartedLetsALaterFailureCardAgain()
    {
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        _workers.Fail = new FlightException("claude --bg did not start");
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "changes", "Two things are wrong.", "README.md:1 no")).Error.ShouldBeNull();
        _workers.Fail = null;
        Row.Raised.ShouldContain(PrReviews.FixFailedKind);

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        Row.Raised.ShouldNotContain(PrReviews.FixFailedKind);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixFailedKind);
    }

    public static TheoryData<string, string> FlightQueueCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var kind in new[] { PrChecks.QueueDropped, PrChecks.MergeDropped })
        {
            foreach (var reason in new[] { "queued", "armed", "leg sent round", "review runs" })
            {
                cases.Add(kind, reason);
            }
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(FlightQueueCases))]
    public async Task AFlightsQueueCardIsHeldWhileTheMergeIsTriedAndShownOnceItIsNot(string kind, string reason)
    {
        WireLegs();
        PutFlight(reason);

        var card = RaiseFlight(kind);

        ShouldBeHeld(card);
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeHeld(card);

        PutFlight("nothing");
        await Settler().LookAsync(slow: false, Ct);

        var shown = _state.FindCard(card.Id).ShouldNotBeNull();
        shown.Held.ShouldBeNull();
        shown.Bin.ShouldBe(CardBin.ForYou);
    }

    [Theory]
    [MemberData(nameof(FlightQueueCases))]
    public async Task AShownQueueCardIsHeldAgainWhenAnotherTryStarts(string kind, string reason)
    {
        WireLegs();
        PutFlight("nothing");
        var card = RaiseFlight(kind);
        card.Held.ShouldBeNull();

        PutFlight(reason);
        await Settler().LookAsync(slow: false, Ct);

        ShouldBeHeld(card);
    }

    [Fact]
    public void AHeldQueueCardOfAMergeThatIsQueuedAgainIsClosedWithOneHandledLine()
    {
        WireLegs();
        PutFlight("leg sent round");
        var card = RaiseFlight(PrChecks.QueueDropped);

        _state.CloseCardsThatWentThrough("flight/TIA7", "queued again", PrChecks.QueueDropped);

        _state.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Closed);
        ListedHandled().ShouldHaveSingleItem().Title.ShouldContain("queued again");
    }

    [Theory]
    [InlineData(PrReviews.QueueDroppedKind)]
    [InlineData(PrReviews.QueueRefusedKind)]
    public async Task AHeldQueueCardOfAHandPrStaysHeldWhileThePrIsQueuedAgain(string kind)
    {
        _clock.Freeze();
        PutRow(PrReviewState.Reviewing);
        var card = Raise(kind, CardBin.ForYou);
        ShouldBeHeld(card);

        _clock.Advance(TimeSpan.FromMinutes(5));
        PutRow();
        _state.PutPrReview(Row with { QueuedAt = _clock.GetUtcNow() });
        await Settler().LookAsync(slow: false, Ct);

        ShouldBeHeld(card);
    }

    [Theory]
    [InlineData(StopGate.UnpushedKind, "leg flies")]
    [InlineData(LegCommander.UnpushedHeadKind, "leg flies")]
    [InlineData(StopGate.UnpushedKind, "node opens the PR")]
    [InlineData(LegCommander.UnpushedHeadKind, "node opens the PR")]
    [InlineData(StopGate.UnpushedKind, "review start due")]
    [InlineData(LegCommander.UnpushedHeadKind, "review start due")]
    public async Task APushCardIsHeldUntilGitIsReadAgainAndWhileAPushIsDue(string kind, string reason)
    {
        var legs = WireLegs();
        legs.Models = new RoleModels(null);
        PutFlight(reason);
        var card = RaiseFlight(kind, kind == StopGate.UnpushedKind ? CardBin.Ring : CardBin.ForYou);
        ShouldBeHeld(card);

        // Not read again yet.
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeHeld(card);

        // Read again, and the push is still due.
        _state.Retries.ShouldNotBeNull().Confirm(card.Id);
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeHeld(card);

        PutFlight("nothing");
        await Settler().LookAsync(slow: false, Ct);

        var shown = _state.FindCard(card.Id).ShouldNotBeNull();
        shown.Held.ShouldBeNull();
        shown.Bin.ShouldBe(kind == StopGate.UnpushedKind ? CardBin.Ring : CardBin.ForYou);
    }

    [Theory]
    [InlineData(PrReviews.FixEndedKind)]
    [InlineData(PrReviews.FixerWorkHeldKind)]
    public async Task APrsCardThatNamesUnpushedCommitsWaitsForTheSweepToReadThemAgain(string kind)
    {
        PutRow();

        var card = _state.RaiseCard(CardBin.ForYou, kind, Subject, $"{kind} on #7", "what happened", unpushed: true);

        ShouldBeHeld(card);
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeHeld(card);

        // The row keeps no fix worktree to read, so the sweep lets the card be shown.
        await _reviews.SweepAsync(Ct);
        await Settler().LookAsync(slow: false, Ct);

        _state.FindCard(card.Id).ShouldNotBeNull().Held.ShouldBeNull();
    }

    [Theory]
    [InlineData(CardKinds.ScriptRefused, SessionState.Idle)]
    [InlineData(CardKinds.ScriptRefused, SessionState.Waiting)]
    [InlineData(CardKinds.ScriptRefused, SessionState.Ended)]
    [InlineData(CardKinds.ScriptUnreviewed, SessionState.Idle)]
    public async Task AScriptCardIsHeldWhileItsSessionWorksAndShownWhenItStops(string kind, SessionState then)
    {
        _state.PutSession(Session("du1-helper", SessionState.Working, "aaaa0001"));
        var card = _state.RaiseCard(CardBin.ForYou, kind, "session/du1-helper/abcd1234", "a script was refused", "detail");
        ShouldBeHeld(card);
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeHeld(card);

        _state.PutSession(Session("du1-helper", then, "aaaa0001"));
        await Settler().LookAsync(slow: false, Ct);

        _state.FindCard(card.Id).ShouldNotBeNull().Held.ShouldBeNull();
    }

    [Fact]
    public void AScriptCardOfNoSessionRowIsShownAtOnce() =>
        _state.RaiseCard(CardBin.ForYou, CardKinds.ScriptRefused, "session/watchtower/abcd1234", "a script was refused", "detail").Held.ShouldBeNull();

    [Fact]
    public async Task ARefusedScriptThatIsHandedOverAgainAndAcceptedClosesItsHeldCardWithOneLine()
    {
        _state.PutSession(Session("du1-helper", SessionState.Working, "aaaa0001"));
        var reviewer = new FakeScriptReviewer { Decide = r => r.Script.Contains("evidence", StringComparison.Ordinal) ? FakeScriptReviewer.Run(r) : FakeScriptReviewer.Refuse(r, 1, "no evidence") };
        var gate = new ScriptGate(_state, reviewer);

        (await gate.ForJobAsync("git branch -D old", WidgetClone, "du1-helper", "du1-helper", Ct, ["x"], readFiles: false)).Runs.ShouldBeFalse();
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == CardKinds.ScriptRefused).ShouldHaveSingleItem();
        ShouldBeHeld(card);
        card.Choices[0].Verb.ShouldBe(Verbs.RunAnyway);

        (await gate.ForJobAsync("git branch -D old # evidence: merged", WidgetClone, "du1-helper", "du1-helper", Ct, readFiles: false)).Runs.ShouldBeTrue();

        _state.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Closed);
        ListedHandled().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain(card.Id);
    }

    [Fact]
    public async Task AnUnreviewedScriptAcceptedLaterClosesItsHeldCardWithOneLine()
    {
        _state.PutSession(Session("du1-helper", SessionState.Working, "aaaa0001"));
        var reviewer = new FakeScriptReviewer { Decide = r => r.Script.Contains("again", StringComparison.Ordinal) ? FakeScriptReviewer.Run(r) : FakeScriptReviewer.Unreviewed(r, "no answer") };
        var gate = new ScriptGate(_state, reviewer);

        (await gate.ForJobAsync("git branch -D old", WidgetClone, "du1-helper", "du1-helper", Ct, readFiles: false)).Runs.ShouldBeFalse();
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == CardKinds.ScriptUnreviewed).ShouldHaveSingleItem();
        ShouldBeHeld(card);

        (await gate.ForJobAsync("git branch -D old # again", WidgetClone, "du1-helper", "du1-helper", Ct, readFiles: false)).Runs.ShouldBeTrue();

        _state.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Closed);
        ListedHandled().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain(card.Id);
    }

    // What a client lists under Handled: a held card, open or closed unshown, is not in it.
    private List<CardRow> ListedHandled() => [.. _state.Cards().Where(c => c.Bin == CardBin.Handled && c.Held is null)];

    private PrReviews ReviewsOn(IGit git) => new(_state, _workers, _github, git, new Planes(git), new RepoCatalog(_state, _options), _options, _clock);

    // PR 7's row with a fix worktree on disk, so git is asked about it.
    private void PutRowWithFixWorktree()
    {
        var folder = Path.Combine(WidgetClone, ".claude", "worktrees", "fix-widget-7");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        PutRow();
        _state.PutPrReview(Row with { FixWorktree = folder, FixerJob = null });
    }

    private sealed class AnsweringGit(Func<IReadOnlyList<string>, GitRun> answer) : IGit
    {
        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken) => Task.FromResult(answer(args));
    }

    private LegCommander WireLegs()
    {
        var planes = new Planes(_git);
        var legs = new LegCommander(_state, _workers, new FakeChecks(), _github, _git, planes, new FlightCommander(_state, planes, _clock, _workers, _github), _options, _clock);
        _state.Retries = new CardRetries(_state, _reviews) { Legs = () => legs };
        return legs;
    }

    // Flight TIA7 with its one leg, made so that the reason to hold is true, or not at all.
    private void PutFlight(string reason)
    {
        var opensPr = reason == "node opens the PR";
        _state.PutFlight(new FlightRow
        {
            Code = "TIA7", Repo = "widget", RepoPath = WidgetClone, Issue = 7, Title = "Something", Branch = "flight/tia7", Worktree = Path.Combine(WidgetClone, "plane"),
            Base = "origin/main", State = FlightState.Flying, CreatedAt = _clock.GetUtcNow(), PullRequest = opensPr ? null : 7,
            MergeQueue = reason == "queued" ? "in the merge queue, position 1" : null,
            MergeWhenGreen = reason == "armed" ? [_github.Prs["acme/widget#7"].Head, "squash"] : null,
            Review = reason switch
            {
                "review runs" => new ReviewRow { State = ReviewState.Reviewing, Reviewer = "du1-tia7-review", StartedAt = _clock.GetUtcNow() },
                "review start due" => new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia7-review", StartedAt = _clock.GetUtcNow(), ReviewedHead = "0123456789abcdef" },
                _ => null,
            },
        });
        var state = reason switch { "leg sent round" => LegState.Planned, "leg flies" => LegState.Flying, _ => LegState.Done };
        _state.PutLeg(new LegRow { Flight = "TIA7", Name = "a", Order = 1, Goal = "g", DoneWhen = "d", State = state });
    }

    private CardRow RaiseFlight(string kind, CardBin bin = CardBin.ForYou) => _state.RaiseCard(bin, kind, "flight/TIA7", $"{kind} on TIA7", "what happened");

    private SessionRow Fixer(SessionState state) => Session("du1-fix-widget-7", state, FixerJob);

    private void PutRow(PrReviewState state = PrReviewState.Reviewed, string? verdict = null, DateTimeOffset? finished = null)
    {
        _state.PutPrReview(new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Url = "https://github.com/acme/widget/pull/7", Base = "main", Head = _github.Prs["acme/widget#7"].Head, ClonePath = WidgetClone,
            Worktree = "", Reviewer = "du1-review-widget-7", State = state, Verdict = verdict, FinishedAt = finished, StartedAt = _clock.GetUtcNow(),
            FixerJob = FixerJob,
        });
    }

    // Makes one reason to hold true.
    private async Task Try(string reason)
    {
        switch (reason)
        {
            case "fixer works":
                _state.PutSession(Fixer(SessionState.Working));
                break;
            case "saved for a restart":
                _state.PutPrReview(Row with { FixerDue = true });
                break;
            case "review runs":
                _state.PutPrReview(Row with { State = PrReviewState.Reviewing });
                break;
            case "waits for a slot":
                _reviews.Models = AdmissionHeld.CapOfOne();
                _state.PutSession(AdmissionHeld.Opus("du1-other-worker"));
                (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
                break;
            default:
                throw new InvalidOperationException($"no such reason: {reason}");
        }
    }

    // And makes it false again.
    private async Task Over(string reason)
    {
        switch (reason)
        {
            case "fixer works":
                _state.PutSession(Fixer(SessionState.Ended));
                break;
            case "saved for a restart":
                _state.PutPrReview(Row with { FixerDue = null });
                break;
            case "review runs":
                _state.PutPrReview(Row with { State = PrReviewState.Reviewed });
                break;
            case "waits for a slot":
                // The slot frees and the start the sweep makes fails: the try is over, and it did not settle anything.
                _state.PutSession(AdmissionHeld.Opus("du1-other-worker", SessionState.Ended));
                _workers.Fail = new FlightException("claude --bg did not start");
                await _reviews.SweepAsync(Ct);
                _workers.Fail = null;
                break;
            default:
                throw new InvalidOperationException($"no such reason: {reason}");
        }
    }

    private CardRow Raise(string kind, CardBin bin, bool fixIt = false) => _state.RaiseCard(bin, kind, Subject, $"{kind} on #7", "what happened",
        fixIt ? [new CardChoice { Label = PrReviews.FixLabel, Verb = Verbs.FixPr, Target = Subject }] : null);

    private CardSettler Settler(NodeState? state = null)
    {
        state ??= _state;
        return new CardSettler(state, new StaleCards(state, _github), new CardFacts(state, _github, () => []), _clock);
    }

    private void ShouldBeHeld(CardRow card)
    {
        var held = _state.FindCard(card.Id).ShouldNotBeNull();
        held.State.ShouldBe(CardState.Open);
        held.Bin.ShouldBe(CardBin.Handled);
        held.Held.ShouldNotBeNull().By.ShouldBe(CardHeld.Retry);
    }
}
