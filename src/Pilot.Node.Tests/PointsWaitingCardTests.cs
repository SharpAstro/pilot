using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The For-you card of a passed PR whose points no fixer has been on for more than one sweep (pilot #2021): once per head, naming what holds them,
/// closed when a fixer starts, the head moves or the PR closes. The base's clock is frozen, so a sweep passes only when a test moves it.
/// </summary>
public sealed class PointsWaitingCardTests : PrFixTestsBase
{
    private const string Point = "Fine.\n\n## Not blocking\n- the title could be shorter in README.md:2\n";

    private TurnOutage? _outage;

    private CardRow[] Waiting => [.. _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.PointsWaitingKind)];

    public PointsWaitingCardTests() => _clock.Freeze();

    /// <summary>A passing review with a point, whose fixer the account's usage limit holds.</summary>
    private async Task HeldByTheLimitAsync()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/widget#7"].Head);
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        _outage = new TurnOutage(_state);
        _reviews.Gate = new StartGate(_state, _clock) { Outage = _outage };
        _outage.OpenLimit(_clock.GetUtcNow().AddHours(1), "usage limit reached", _clock.GetUtcNow());
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "approve", Point)).Error.ShouldBeNull();
        Fixers.ShouldBeEmpty();
    }

    private async Task PastASweepAsync()
    {
        await _reviews.SweepAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(2));
        await _reviews.SweepAsync(Ct);
    }

    [Fact]
    public async Task PointsWithNoFixerPastASweepRaiseOneCardThatNamesTheHold()
    {
        await HeldByTheLimitAsync();
        await _reviews.SweepAsync(Ct);
        Waiting.ShouldBeEmpty("one sweep is not a wait");

        await PastASweepAsync();

        var card = Waiting.ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("limit");
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.FixPr);

        _state.CloseCardsAbout(card.Subject, "dismissed", PrReviews.PointsWaitingKind);
        await PastASweepAsync();
        Waiting.ShouldBeEmpty("once per head");
    }

    [Fact]
    public async Task ItClosesWhenAFixerStarts()
    {
        await HeldByTheLimitAsync();
        await PastASweepAsync();
        Waiting.ShouldHaveSingleItem();

        _clock.Advance(TimeSpan.FromMinutes(1));
        _outage.ShouldNotBeNull().Lift(_clock.GetUtcNow(), "test", "the limit has passed").ShouldBeTrue();
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
        Waiting.ShouldBeEmpty();
    }

    [Fact]
    public async Task ItClosesWhenTheHeadMoves()
    {
        await HeldByTheLimitAsync();
        await PastASweepAsync();
        Waiting.ShouldHaveSingleItem();

        SomeoneElsePushes("more");
        await _reviews.SweepAsync(Ct);

        Waiting.ShouldBeEmpty();
    }

    [Fact]
    public async Task ItClosesWhenThePrCloses()
    {
        await HeldByTheLimitAsync();
        await PastASweepAsync();
        Waiting.ShouldHaveSingleItem();

        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "CLOSED" };
        await _reviews.SweepAsync(Ct);

        Waiting.ShouldBeEmpty();
    }

    [Fact]
    public async Task AClaimedHeadRaisesNone()
    {
        await HeldByTheLimitAsync();
        (await Run(Verbs.ClaimPr, "acme/widget#7", "du1-author", "making it myself")).Error.ShouldBeNull();

        await PastASweepAsync();

        Waiting.ShouldBeEmpty();
    }
}
