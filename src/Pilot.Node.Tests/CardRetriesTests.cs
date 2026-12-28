using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #2220: a card about a fixer or a review that failed is held while the same thing is tried again, and shown when that has failed too or
/// nothing tries any more. Rows and sessions are put in the store, the node's clock and git are the base's fakes: no process.
/// </summary>
public sealed class CardRetriesTests : PrFixTestsBase
{
    private const string Subject = "pr/acme/widget#7";
    private const string FixerJob = "feed0001";

    public CardRetriesTests() => _state.Retries = new CardRetries(_state, _reviews);

    public static TheoryData<string, string> FixerCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var kind in new[] { PrReviews.FixFailedKind, PrReviews.FixEndedKind, PrReviews.FixHeadMovedKind, PrReviews.PushedUnreviewedKind })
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

        // A queued review that is admitted closes its own "did not start" card and a stall card ("a fresh review started"), and the start failing
        // raises the "did not start" card: one card either way.
        var replaced = reason == "waits for a slot" && kind is PrReviews.WaitingKind or LegWatch.ReviewStalled;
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
    [InlineData(PrReviews.FixHeadMovedKind)]
    [InlineData(PrReviews.PushedUnreviewedKind)]
    [InlineData(PrReviews.LostKind)]
    [InlineData(PrReviews.WaitingKind)]
    public async Task AVerdictSinceTheCardClosesAHeldOneWithOneHandledLine(string kind)
    {
        _clock.Freeze();
        PutRow(PrReviewState.Reviewing);
        _state.PutSession(Fixer(SessionState.Working));
        var card = Raise(kind, CardBin.ForYou);
        ShouldBeHeld(card);

        _clock.Advance(TimeSpan.FromMinutes(5));
        PutRow(PrReviewState.Reviewed, finished: _clock.GetUtcNow(), verdict: "approve");
        await Settler().LookAsync(slow: false, Ct);

        var closed = _state.FindCard(card.Id).ShouldNotBeNull();
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldContain("gave its verdict (approve)");
        _state.Cards().Where(c => c.Kind == StaleCards.HandledKind).ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain(card.Id);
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
