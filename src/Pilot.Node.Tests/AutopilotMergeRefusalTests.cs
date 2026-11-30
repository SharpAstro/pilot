using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL864: the node's own merge acts on the refusal's class. A node wait is no card and is asked again once it ends; a refusal that
/// passes by itself is asked again on a backoff and rings on the third failure only; a person's rings at once, naming what failed, what was
/// tried and the one action, and never offers a merge again while the cause holds.
/// </summary>
public sealed class AutopilotMergeRefusalTests : ReviewTestsBase
{

    private PrChecks Checks(TimeProvider? clock = null) => new(_state, _github, clock ?? TimeProvider.System, _flights, _legs);

    private CardRow[] Refused() => [.. _state.Cards().Where(c => c.Kind == PrChecks.NodeMergeRefused)];

    private void NoRefusalRaised()
    {
        Refused().ShouldBeEmpty();
        // Any(...) rather than ShouldNotContain(...): Shouldly's takes an expression tree, which cannot hold an 'is' pattern.
        _state.Cards().Any(c => c.Kind is LegCommander.MergeFailed or PrChecks.MergeDropped).ShouldBeFalse();
    }

    // A refusal the node classified as passing (a 5xx by default), thrown while the merge reads the PR: the first <paramref name="failures"/> asks fail.
    private Func<int> PassingFailures(int failures, MergeRefusal? refusal = null, string message = "HTTP 503 Service Unavailable from GitHub")
    {
        var thrown = 0;
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.PullRequestAsync) && _state.Merges().Any(m => m.Open) && thrown < failures)
            {
                thrown++;
                throw new MergeBlockedException(refusal ?? MergeRefusals.Passing, message);
            }
            return Task.CompletedTask;
        };
        return () => thrown;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LegsNotDoneGivesNoCardAndTheMergeGoesThroughOnceTheLegIsDone_PDF446()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("44");
        var notes = _state.Legs(flight.Code).Single() with { Name = "review-notes", State = LegState.Flying };
        _state.PutLeg(notes);
        var checks = Checks();

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        _state.Merges().ShouldBeEmpty();
        NoRefusalRaised();

        // PIL1294: the leg's wait closed the PR-ready card quietly, so the first look that finds every leg done restores the card (the node merges
        // only from one) and the look after it presses its Merge; the second look in each pair below is that follow-up.
        // The restore raises the card only for the head the review passed (a PR moved on since is reviewed again), so the PR is at it.
        _github.Pr = _github.Pr! with { Head = _state.Flights().Single(f => f.Code == flight.Code).Review!.ReviewedHead! };
        _state.PutLeg(notes with { State = LegState.Done });
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        _state.Merges().ShouldNotBeEmpty();
        NoRefusalRaised();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHoldingFlightGivesNoCardAndIsAskedOnceCleared()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("45");
        _state.PutFlight(F(flight.Code) with { Holding = new FlightHolding { Reason = "waiting for a sibling", Since = DateTimeOffset.UtcNow, By = "watchtower" } });
        var checks = Checks();

        await checks.LookAsync(Ct);

        _state.Merges().ShouldBeEmpty();
        NoRefusalRaised();

        _state.PutFlight(F(flight.Code) with { Holding = null });
        await checks.LookAsync(Ct);

        _state.Merges().ShouldNotBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHeadThatMovedIsTheNodesWaitNoCardAndIsAskedAgainOnceItIsBack()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("46");
        var reviewed = _github.Pr!;
        _github.Pr = reviewed with { Head = "beef0000beef0000" };
        var checks = Checks();

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        NoRefusalRaised();

        // The wait is over: the head is not marked as tried, so the same head is asked now.
        _github.Pr = reviewed;
        await checks.LookAsync(Ct);

        _github.Merged.ShouldNotBeEmpty();
        NoRefusalRaised();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGitHubFailureThatPassesIsAskedAgainOnABackoffAndRingsOnTheThirdFailure()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("47");
        var thrown = PassingFailures(int.MaxValue);
        var clock = new ShiftedClock();
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        // Asked again only when the backoff has run out: a look a moment later does not ask.
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);

        clock.Advance(PrChecks.PassingBackoff[0] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        NoRefusalRaised();

        clock.Advance(PrChecks.PassingBackoff[1] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(3);

        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Title.ShouldContain("3 times");
        card.Detail.ShouldNotBeNull().ShouldContain("HTTP 503");
        card.Detail.ShouldContain("asked GitHub to merge 3 times");
        card.Detail.ShouldContain("What to do:");
        card.Choices.ShouldHaveSingleItem().Label.ShouldContain("again");

        // Not asked a fourth time: the person's card is the answer now, however long it waits.
        clock.Advance(TimeSpan.FromHours(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(3);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGitHubFailureThatPassesOnTheSecondTryRingsNothingAndMerges()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("48");
        var thrown = PassingFailures(1);
        var clock = new ShiftedClock();
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        clock.Advance(PrChecks.PassingBackoff[0] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);

        _github.Merged.ShouldHaveSingleItem();
        NoRefusalRaised();
        _state.Cards().Where(c => c.Bin == CardBin.Ring && c.Kind != LegCommander.PrReady).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGraphQlInternalErrorAnswerIsAskedAgainAtTheNextLookAndRingsNothing_1518()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("1518");
        _github.MergeScript.Enqueue("Something went wrong while executing your query on 2026-11-30T07:40:27Z. Please include `05A6:34A7C4:4603A5F:6D44657:6B0D286A` when reporting this issue.");
        var checks = Checks();

        await checks.LookAsync(Ct);

        NoRefusalRaised();
        _github.Merged.ShouldBeEmpty();
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();

        await checks.LookAsync(Ct);

        _github.Merged.ShouldHaveSingleItem();
        NoRefusalRaised();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGraphQlInternalErrorIsAPassingRefusalAskedAgainAfterOneAndFourMinutesAndRungAtThePassingTriesBeforeRing_1518()
    {
        const string Said = "Something went wrong while executing your query on 2026-11-30T07:40:27Z. Please include `05A6:34A7C4:4603A5F:6D44657:6B0D286A` when reporting this issue.";
        // The answer sorts as the passing class, the one whose backoff and ring the rest of this test drives with GitHub's own text.
        var refusal = MergeRefusals.Of(MergeAnswers.Classify(1, "", Said).Kind);
        refusal.Class.ShouldBe(Pilot.Contracts.MergeRefusalClass.Passing);

        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("1519");
        var thrown = PassingFailures(int.MaxValue, refusal, Said);
        var clock = new ShiftedClock();
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        // Not asked before the first backoff (1 minute) has run out.
        clock.Advance(PrChecks.PassingBackoff[0] - TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);

        clock.Advance(TimeSpan.FromSeconds(2));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        NoRefusalRaised();

        // Nor before the second (4 minutes).
        clock.Advance(PrChecks.PassingBackoff[1] - TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);

        clock.Advance(TimeSpan.FromSeconds(2));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(PrChecks.PassingTriesBeforeRing);

        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("Something went wrong while executing your query");

        // The person's card is the answer now: no further ask.
        clock.Advance(TimeSpan.FromHours(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(PrChecks.PassingTriesBeforeRing);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABaseBranchModifiedAnswerRetriesByBringingTheBranchUpToDateAndRingsNothing()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("49");
        _github.MergeScript.Enqueue("GraphQL: Base branch was modified. Review and try the merge again.");

        await Checks().LookAsync(Ct);

        NoRefusalRaised();
        _github.Merged.ShouldBeEmpty();
        _state.Cards(openOnly: true).Where(c => c.Bin == CardBin.Ring && c.Kind != LegCommander.PrReady).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnApprovalNeededRingsWithApproveOnGitHubAndNoMergeAgain()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("50");
        _github.Merge = GhAnswers.MergeState(MergeKinds.Blocked, review: true);

        await Checks().LookAsync(Ct);

        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Link.ShouldBe(F(flight.Code).PullRequestUrl);
        card.Detail.ShouldNotBeNull().ShouldContain("a review is required");
        card.Detail.ShouldContain("What the node tried: asked GitHub to merge once");
        card.Detail.ShouldContain("Approve the PR on GitHub");
        var choice = card.Choices.ShouldHaveSingleItem();
        choice.Label.ShouldBe("I approved it");
        choice.Verb.ShouldNotBe(Verbs.Merge);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedRequiredCheckRingsWithReRunTheFailedCheckAndNoMergeAgain()
    {
        NodeAdvances();
        // The look read the checks as passing; the merge's own read of them says one failed.
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("51");
        // Summary also answers the look's own read of the checks, so it turns failing only once the merge has begun and asks again.
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.PullRequestAsync) && _state.Merges().Any(m => m.Open))
            {
                _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 2, 3);
            }
            return Task.CompletedTask;
        };

        await Checks().LookAsync(Ct);

        var card = _state.Cards().Where(c => c.Kind == PrChecks.NodeMergeRefused).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("checks fail");
        card.Detail.ShouldContain("Run the failed check again");
        var choice = card.Choices.ShouldHaveSingleItem();
        choice.Label.ShouldBe("Run the check again");
        choice.Verb.ShouldBe(Verbs.RerunChecks);
        choice.Target.ShouldBe(Verbs.FlightTarget(flight.Code));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AClosedPrIsAForYouCardWithNoChoice()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("52");
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.PullRequestAsync) && _state.Merges().Any(m => m.Open) && _github.Pr is { State: "OPEN" } open)
            {
                _github.Pr = open with { State = "CLOSED" };
            }
            return Task.CompletedTask;
        };

        await Checks().LookAsync(Ct);

        F(flight.Code).State.ShouldNotBe(FlightState.Landed);
        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Choices.ShouldBeEmpty();
        card.Detail.ShouldNotBeNull().ShouldContain("What to do:");
    }

    // A person's refusal on the node's own merge path: it rings once with the one action, and a merge is never what the button offers.
    private async Task<CardRow> RingsFor(string issue, Action<FlightRow> arrange, string label)
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed(issue);
        arrange(F(flight.Code));

        await Checks().LookAsync(Ct);

        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Link.ShouldBe(F(flight.Code).PullRequestUrl);
        card.Detail.ShouldNotBeNull().ShouldContain("What the node tried: asked GitHub to merge once");
        var choice = card.Choices.ShouldHaveSingleItem();
        choice.Label.ShouldBe(label);
        choice.Verb.ShouldNotBe(Verbs.Merge);
        return card;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChangesRequestedRingsWithReadTheRequestedChanges()
    {
        var card = await RingsFor("53", _ => _github.Merge = GhAnswers.MergeState(MergeKinds.ChangesRequested), "I read the changes");

        card.Detail.ShouldNotBeNull().ShouldContain("Read the changes a review on GitHub asks for");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ADraftPrRingsWithMarkReadyOnGitHubNotApprove()
    {
        var card = await RingsFor("54", _ => _github.Merge = GhAnswers.MergeState(MergeKinds.Blocked, draft: true), "I marked it ready");

        card.Detail.ShouldNotBeNull().ShouldContain("mark it ready for review on GitHub");
        card.Detail.ShouldNotContain("Approve the PR");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnOpenDesignQuestionRingsWithAnswerTheDesignQuestionNamingItsCard()
    {
        var card = await RingsFor("55", flight =>
        {
            var own = PrRef.Parse(flight.PullRequestUrl).ShouldNotBeNull();
            _state.RaiseCard(CardBin.ForYou, PrReviews.DesignKind, Verbs.PrTarget(own.Repo, own.Number), "Which way?");
        }, "I answered it");

        // The detail is where the person finds the card to answer: the refusal's own words name it.
        card.Detail.ShouldNotBeNull().ShouldContain("has an open design question (card ");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightWhosePrIsGoneRingsWithOpenThePrAgain()
    {
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.PullRequestAsync) && _state.Merges().Any(m => m.Open))
            {
                _github.Pr = null;
            }
            return Task.CompletedTask;
        };

        var card = await RingsFor("56", _ => { }, "Open the PR again");

        card.Choices.Single().Verb.ShouldBe(Verbs.OpenPr);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARefusalNothingClassifiedRingsWithNoChoiceNotQuietlyForYou()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("57");
        _github.MergeAnswers = "GraphQL: Merging is not currently allowed (mergePullRequest)";

        await Checks().LookAsync(Ct);

        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Choices.ShouldBeEmpty();
        card.Detail.ShouldNotBeNull().ShouldContain("GraphQL: Merging is not currently allowed (mergePullRequest)");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AConflictThatStaysRingsSayingItIsAConflictAndOffersNoMergeAgain()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("58");
        var thrown = PassingFailures(int.MaxValue, MergeRefusals.Conflicting, "#63 conflicts with its base, so GitHub cannot merge it");
        var clock = new ShiftedClock();
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        clock.Advance(PrChecks.PassingBackoff[0] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        clock.Advance(PrChecks.PassingBackoff[1] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);

        // A conflict ask also has the node try the branch update, which reads the PR again: each ask throws more than once.
        thrown().ShouldBeGreaterThanOrEqualTo(3);
        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("conflicts with its base");
        card.Detail.ShouldContain("no failure of GitHub's");
        card.Choices.ShouldBeEmpty();
        card.Summary.ShouldNotBeNull().ShouldContain("still conflicted with its base after 3 tries");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnceTheApprovalCardIsClosedTheHeadIsAskedAgainAndMerges()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("59");
        _github.Merge = GhAnswers.MergeState(MergeKinds.Blocked, review: true);
        var checks = Checks();

        await checks.LookAsync(Ct);
        var card = Refused().ShouldHaveSingleItem();
        _github.Merged.ShouldBeEmpty();

        // Still open: not asked again, and no second card.
        await checks.LookAsync(Ct);
        Refused().ShouldHaveSingleItem();
        _github.Merged.ShouldBeEmpty();

        // The person approved on GitHub and pressed the button: the card closes, and the same head is asked again.
        _github.Merge = null;
        _state.CloseCard(card.Id, "approved on GitHub; the node asks again", "tests").ShouldBeTrue();
        await checks.LookAsync(Ct);

        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnArmedMergeGitHubFailsOnIsAskedAgainOnTheSameBackoffAndRingsOnTheThirdFailure()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Pending;
        var (flight, _) = await Passed("60");
        var clock = new ShiftedClock();
        var checks = Checks(clock);
        await checks.LookAsync(Ct);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        _github.Checks = ChoiceStatus.Passing;
        // The armed loop reads the PR itself before it asks the merge, and a failure there is no refusal: only the merge verb's own
        // read of the PR (made while the merge command is under way) fails, as the passing refusal the verb throws. A 5xx answer to the merge call is
        // no refusal either: the verb arms the merge again on it.
        var asked = 0;
        // The verb's own read is the one made while the flight's merge command is under way: the armed loop reads before it asks.
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.PullRequestAsync) && _legs.IsMerging(flight.Code))
            {
                asked++;
                throw new MergeBlockedException(MergeRefusals.Passing, "HTTP 503 Service Unavailable from GitHub");
            }
            return Task.CompletedTask;
        };
        Func<int> thrown = () => asked;

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        NoRefusalRaised();

        // Asked again only when the backoff has run out.
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);

        clock.Advance(PrChecks.PassingBackoff[0] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        NoRefusalRaised();

        clock.Advance(PrChecks.PassingBackoff[1] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(3);

        // The third failure lets the merge go and rings, once, with the failure's words and the merge again as the one choice.
        F(flight.Code).MergeWhenGreen.ShouldBeNull();
        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Title.ShouldContain("armed");
        card.Title.ShouldContain("3 times");
        card.Detail.ShouldNotBeNull().ShouldContain("HTTP 503");
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Merge);
        _state.Cards().Any(c => c.Kind == PrChecks.MergeDropped).ShouldBeFalse();

        clock.Advance(TimeSpan.FromHours(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(3);
        Refused().ShouldHaveSingleItem();
    }
}
