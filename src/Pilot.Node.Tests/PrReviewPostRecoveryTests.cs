using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1711: a review whose post a node restart cut off (PostingAt set, PostedId never written; Console.Lib#120's fourth verdict, 2026-12-03)
/// is settled on the first sweep after the start: GitHub is looked at, the post found is recorded, one GitHub never got is posted once, and one
/// GitHub cannot say about gets the not-answered card. A fresh PrReviews on the same state stands for the restart.
/// </summary>
public sealed class PrReviewPostRecoveryTests : PrReviewTestsBase
{
    private static readonly PrRef Widget = new("acme", "widget", 7);

    private readonly StringWriter _log = new();

    private PrReviewRow Current(PrReviews reviews) => reviews.Of(Widget).ShouldNotBeNull();

    /// <summary>
    /// A review whose verdict the node posted itself, the call reaching GitHub and then cancelled by the node's own stop. Returns the review as the
    /// first node left it: reviewed, PostingAt set, no PostedId, no card.
    /// </summary>
    private async Task CutPost(string verdict)
    {
        _github.Login = "ada";
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);
        SelfPosting(clock: _clock);
        var first = _selfPosting.ShouldNotBeNull();
        (await first.RunAsync(new CommandRequest { Verb = Verbs.ReviewPr, Target = "pr/acme/widget#7", Who = "controller" }, Ct)).Error.ShouldBeNull();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _github.AfterPost = stopping.Cancel;
        _github.PostThenFails = new OperationCanceledException(stopping.Token);

        await Should.ThrowAsync<OperationCanceledException>(() => first.RunAsync(new CommandRequest
        {
            Verb = Verbs.PrVerdict, Target = "pr/acme/widget#7", Who = Current(first).Reviewer, Args = [verdict, "Fine.", .. verdict == "changes" ? new[] { "src/A.cs:1 wrong" } : []],
        }, stopping.Token));

        _github.AfterPost = null;
        _github.PostThenFails = null;
        var row = Current(first);
        (row.State, row.PostedId).ShouldBe((PrReviewState.Reviewed, null));
        row.PostingAt.ShouldNotBeNull();
        row.Card.ShouldBeNull();
        _github.Posted.Count.ShouldBe(1);
    }

    /// <summary>A node started on the store the first one wrote: its own state and reviews, the same fakes, posting itself as the node does.</summary>
    private (NodeState State, PrReviews Reviews) Restarted()
    {
        var state = new NodeState(_journal, TimeProvider.System);
        var git = _git;
        var reviews = new PrReviews(state, _workers, _github, git, new Planes(git), new RepoCatalog(state, _options), _options, _clock)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
            Error = _log,
        };
        return (state, reviews);
    }

    [Fact]
    public async Task APostThatReachedGitHubAndWasCutByTheStopIsFoundRecordedAndTheReviewEndsWithItsReviewerStopped()
    {
        await CutPost("approve");
        var reviewer = Current(_selfPosting!).ReviewerJob.ShouldNotBeNull();
        var (state, reviews) = Restarted();

        await reviews.SweepAsync(Ct);

        var row = reviews.Of(Widget).ShouldNotBeNull();
        var made = _github.ReviewsOnPrs.Single().Review;
        (row.PostedId, row.PostedState, row.PostedUrl).ShouldBe((made.Id, made.State, made.Url));
        row.State.ShouldBe(PrReviewState.Closed);
        _workers.Stopped.ShouldContain(reviewer);
        var line = state.Cards().Where(c => c.Kind == PrReviews.PostedKind).ShouldHaveSingleItem();
        (line.Bin, line.Title).ShouldBe((CardBin.Handled, "acme/widget#7: pilot's review posted, approve"));
        line.Detail.ShouldNotBeNull().ShouldContain("as the node restarted");
        _github.Posted.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AReviewByAnotherLoginOrAnOtherHeadOrBeforeThePostIsNotTheOne()
    {
        await CutPost("approve");
        var mine = _github.ReviewsOnPrs.Single();
        while (_github.ReviewsOnPrs.TryDequeue(out _))
        {
        }
        var at = Current(_selfPosting!).PostingAt!.Value;
        _github.ReviewsOnPrs.Enqueue((mine.Repo, mine.Number, mine.Review with { Id = 1, Login = "bob" }));
        _github.ReviewsOnPrs.Enqueue((mine.Repo, mine.Number, mine.Review with { Id = 2, CommitId = "0000000000000000000000000000000000000000" }));
        _github.ReviewsOnPrs.Enqueue((mine.Repo, mine.Number, mine.Review with { Id = 3, SubmittedAt = at - TimeSpan.FromMinutes(5) }));
        var (_, reviews) = Restarted();

        await reviews.SweepAsync(Ct);

        // None is the post: GitHub never had it, so it was posted once more and that one is recorded.
        _github.Posted.Count.ShouldBe(2);
        reviews.Of(Widget).ShouldNotBeNull().PostedId.ShouldBe(9002);
    }

    [Fact]
    public async Task APostGitHubNeverGotIsPostedExactlyOnce()
    {
        await CutPost("approve");
        while (_github.ReviewsOnPrs.TryDequeue(out _))
        {
        }
        var (_, reviews) = Restarted();

        await reviews.SweepAsync(Ct);

        _github.Posted.Count.ShouldBe(2);
        var row = reviews.Of(Widget).ShouldNotBeNull();
        row.PostedId.ShouldBe(9002);
        row.PostRetryAt.ShouldBeNull();

        await reviews.SweepAsync(Ct);
        await reviews.SweepAsync(Ct);
        _github.Posted.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GitHubUnableToSayGivesTheReadyCardWithoutPostAndSetsCardOnce()
    {
        _github.ReviewsCannotSay = true;
        await CutPost("approve");
        var (state, reviews) = Restarted();

        await reviews.SweepAsync(Ct);

        var row = reviews.Of(Widget).ShouldNotBeNull();
        var card = state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.ReadyKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Choices.ShouldNotContain(c => c.Label == PrReviews.PostLabel);
        row.Card.ShouldBe(card.Id);
        row.PostedId.ShouldBeNull();
        row.State.ShouldBe(PrReviewState.Reviewed);
        _github.Posted.Count.ShouldBe(1);

        await reviews.SweepAsync(Ct);
        state.Cards().Count(c => c.Kind == PrReviews.ReadyKind).ShouldBe(1);
    }

    [Fact]
    public async Task GitHubFailingToListGivesTheSameCardAsItAnsweringNull()
    {
        _github.ReviewsFail = new FlightException("gh could not list the reviews of acme/widget#7: boom");
        await CutPost("approve");
        var (state, reviews) = Restarted();

        await reviews.SweepAsync(Ct);

        var card = state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.ReadyKind).ShouldHaveSingleItem();
        card.Choices.ShouldNotContain(c => c.Label == PrReviews.PostLabel);
        card.Detail.ShouldNotBeNull().ShouldContain("boom");
        reviews.Of(Widget).ShouldNotBeNull().Card.ShouldBe(card.Id);
    }

    [Fact]
    public async Task AChangesVerdictWhosePostWasFoundStartsItsFixerAsFixAfterPostWouldHave()
    {
        await CutPost("changes");
        var (state, reviews) = Restarted();
        // The restarted state holds the first node's cards; the cut verdict never reached its fixer, so none of the fixer's is there yet.
        state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixOfferKind);

        await reviews.SweepAsync(Ct);

        // acme/widget is tracked and the PR's author is not gh's login (ada), so FixAfterPostAsync offers the fix instead of starting it.
        state.Cards().ShouldContain(c => c.Kind == PrReviews.FixOfferKind, string.Join(", ", state.Cards().Select(c => c.Kind)) + " | fixer " + reviews.Of(Widget)?.Fixer + " round " + reviews.Of(Widget)?.FixRound + " author " + reviews.Of(Widget)?.Author);
    }

    [Fact]
    public async Task ARateLimitedLookIsTriedAgainOnALaterSweep()
    {
        await CutPost("approve");
        var (state, reviews) = Restarted();
        _github.ReviewsFail = new RateLimitedException("rate limit exceeded", null);

        await reviews.SweepAsync(Ct);

        var row = reviews.Of(Widget).ShouldNotBeNull();
        (row.State, row.PostedId).ShouldBe((PrReviewState.Reviewed, null));
        row.PostingAt.ShouldNotBeNull();
        state.Cards().ShouldNotContain(c => c.Kind == PrReviews.ReadyKind || c.Kind == PrReviews.PostedKind);
        _github.ReviewsListed.ShouldBe(1);

        _github.ReviewsFail = null;
        await reviews.SweepAsync(Ct);

        _github.ReviewsListed.ShouldBe(2);
        reviews.Of(Widget).ShouldNotBeNull().PostedId.ShouldNotBeNull();
        _github.Posted.Count.ShouldBe(1);
    }

    /// <summary>Console.Lib#120's own reviews (gh api repos/SharpAstro/Console.Lib/pulls/120/reviews, trimmed to the fields read, 2026-12-06), as one page and as --slurp's pages.</summary>
    private const string Sample = """
        [{"id":6164367542,"user":{"login":"sebgod"},"state":"COMMENTED","html_url":"https://github.com/SharpAstro/Console.Lib/pull/120#pullrequestreview-6164367542","submitted_at":"2026-12-03T05:51:50Z","commit_id":"4e6e004aa20fe2256657923ee601ed22abc27534"},
         {"id":6164434427,"user":{"login":"sebgod"},"state":"COMMENTED","html_url":"https://github.com/SharpAstro/Console.Lib/pull/120#pullrequestreview-6164434427","submitted_at":"2026-12-03T05:59:15Z","commit_id":"7262a99a02f0157dc1289681af24de4163457a60"},
         {"id":1,"user":{"login":"x"},"state":"PENDING","html_url":"u","commit_id":"c"}]
        """;

    [Fact]
    public void TheReviewsOfARealGhApiAnswerAreParsedPagedOrNotAndAPendingOneIsLeftOut()
    {
        var expected = new ReviewOnPr(6164434427, "COMMENTED", "7262a99a02f0157dc1289681af24de4163457a60", DateTimeOffset.Parse("2026-12-03T05:59:15Z"), "sebgod",
            "https://github.com/SharpAstro/Console.Lib/pull/120#pullrequestreview-6164434427");

        var flat = GhCli.ParseReviews(Sample);
        var paged = GhCli.ParseReviews($"[{Sample},{Sample}]");

        flat.Count.ShouldBe(2);
        flat[1].ShouldBe(expected);
        paged.Count.ShouldBe(4);
        GhCli.ParseReviews("[]").ShouldBeEmpty();
    }
}
