using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The read of a PR's review threads and the match of each to the finding it answers (pilot #1970): all on samples, no gh.</summary>
public sealed class ReviewThreadsTests
{
    private const string Sample = """
        {"data":{"repository":{"pullRequest":{"reviewThreads":{"nodes":[
          {"id":"T1","path":"src/A.cs","line":12,"originalLine":10,"isResolved":true,"resolvedBy":{"login":"ada"},
           "comments":{"nodes":[
             {"databaseId":101,"body":"first body","createdAt":"2026-12-01T10:00:00Z","author":{"login":"pilot"},"pullRequestReview":{"databaseId":55}},
             {"databaseId":102,"body":"no, keep it","createdAt":"2026-12-01T11:00:00Z","author":{"login":"ada"},"authorAssociation":"MEMBER","pullRequestReview":{"databaseId":56}}]}},
          {"id":"T2","path":"src/B.cs","line":null,"originalLine":3,"isResolved":false,"resolvedBy":null,
           "comments":{"nodes":[{"databaseId":201,"body":"other","createdAt":"2026-12-01T10:00:00Z","author":null,"pullRequestReview":null}]}}
        ]}}}}}
        """;

    private static PrReviewRow Review(long? postedId, params PrFinding[] findings) => new()
    {
        Repo = "acme/widget", Number = 7, Head = "abcdef0123456789", Base = "main", FixWorktree = "/r/fix", Url = "https://github.com/acme/widget/pull/7",
        ClonePath = "/r", Worktree = "/r/w", Reviewer = "r", State = PrReviewState.Closed, StartedAt = DateTimeOffset.UnixEpoch,
        PostedId = postedId, Findings = [.. findings],
    };

    private static PrFinding Finding(string path, int line, string body, bool inline = true) => new() { Path = path, Line = line, Body = body, Inline = inline };

    [Fact]
    public void TheAnswerOfGhIsParsedIntoThreadsAndComments()
    {
        var threads = GhCli.ParseReviewThreads(Sample).ShouldNotBeNull();

        threads.Count.ShouldBe(2);
        var first = threads[0];
        (first.Id, first.Path, first.Line, first.OriginalLine, first.IsResolved, first.ResolvedBy).ShouldBe(("T1", "src/A.cs", 12, 10, true, "ada"));
        first.Comments.Select(c => (c.DatabaseId, c.Author, c.Body, c.ReviewId)).ShouldBe([(101L, "pilot", "first body", (long?)55), (102L, "ada", "no, keep it", 56)]);
        first.Comments[1].CreatedAt.ShouldBe(DateTimeOffset.Parse("2026-12-01T11:00:00Z"));
        first.Comments.Select(c => c.Association).ShouldBe([null, "MEMBER"]);
        GhCli.ReviewThreadsQuery.ShouldContain("author{login} authorAssociation ");
        threads[1].Line.ShouldBeNull();
        threads[1].ResolvedBy.ShouldBeNull();
        threads[1].Comments[0].Author.ShouldBe("");
        threads[1].Comments[0].ReviewId.ShouldBeNull();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"data\":{\"repository\":null}}")]
    public void AnAnswerWithNoThreadsIsNull(string answer) => GhCli.ParseReviewThreads(answer).ShouldBeNull();

    [Fact]
    public void AThreadIsMatchedToItsFindingByReviewPathLineAndBodyAndHoldsTheRepliesAndTheResolution()
    {
        var threads = GhCli.ParseReviewThreads(Sample).ShouldNotBeNull();

        var matched = ReviewThreads.Match(Review(55, Finding("src/A.cs", 12, "first body")), threads).ShouldHaveSingleItem();

        matched.Replies.ShouldHaveSingleItem().ShouldBe(new ThreadReply("comment:102", "ada", "no, keep it", DateTimeOffset.Parse("2026-12-01T11:00:00Z")));
        matched.Resolved.ShouldBeTrue();
        matched.ResolvedBy.ShouldBe("ada");
        matched.ResolvedKey.ShouldBe("resolved:T1");
    }

    [Fact]
    public void TheOriginalLineMatchesToo() =>
        ReviewThreads.Match(Review(55, Finding("src/A.cs", 10, "first body")), GhCli.ParseReviewThreads(Sample)).ShouldHaveSingleItem();

    [Theory]
    [InlineData(99, "src/A.cs", 12, "first body")] // another review's thread
    [InlineData(55, "src/Z.cs", 12, "first body")] // another file
    [InlineData(55, "src/A.cs", 40, "first body")] // another line
    [InlineData(55, "src/A.cs", 12, "a different body")]
    public void AnotherReviewsFileLineOrBodyIsNotMatched(long review, string path, int line, string body) =>
        ReviewThreads.Match(Review(review, Finding(path, line, body)), GhCli.ParseReviewThreads(Sample)).ShouldBeEmpty();

    [Fact]
    public void WithNoPostedReviewPathLineAndBodyAloneDecide() =>
        ReviewThreads.Match(Review(null, Finding("src/A.cs", 12, "first body")), GhCli.ParseReviewThreads(Sample)).ShouldHaveSingleItem();

    [Fact]
    public void ANotInlineFindingHasNoThread() =>
        ReviewThreads.Match(Review(55, Finding("src/A.cs", 12, "first body", inline: false)), GhCli.ParseReviewThreads(Sample)).ShouldBeEmpty();

    [Theory]
    [InlineData("ada", "OWNER", true)]
    [InlineData("ada", "MEMBER", true)]
    [InlineData("ada", "COLLABORATOR", true)]
    [InlineData("ada", "CONTRIBUTOR", false)]
    [InlineData("ada", "FIRST_TIME_CONTRIBUTOR", false)]
    [InlineData("ada", "NONE", false)]
    [InlineData("ada", null, false)]
    [InlineData("Pilot", null, true)] // the login the review was posted as: the person's own
    public void AReplyCountsWhenItsWriterHasASayInTheRepo(string author, string? association, bool counts)
    {
        var thread = new ReviewThread("T9", "a.cs", 1, 1, false, null,
            [new ReviewThreadComment(1, "pilot", "body", DateTimeOffset.UnixEpoch, 5), new ReviewThreadComment(2, author, "words", DateTimeOffset.UnixEpoch, 5, association)]);

        var matched = ReviewThreads.Match(Review(5, Finding("a.cs", 1, "body")), [thread]).ShouldHaveSingleItem();

        matched.HasNews.ShouldBe(counts);
        matched.Replies.Count.ShouldBe(counts ? 1 : 0);
    }

    [Fact]
    public void AThreadWithOnlyTheFindingsOwnCommentHasNoRepliesAndIsNotResolved()
    {
        var thread = new ReviewThread("T9", "a.cs", 1, 1, false, null, [new ReviewThreadComment(1, "pilot", "body", DateTimeOffset.UnixEpoch, 5)]);

        var matched = ReviewThreads.Match(Review(5, Finding("a.cs", 1, "body")), [thread]).ShouldHaveSingleItem();

        matched.Replies.ShouldBeEmpty();
        matched.Resolved.ShouldBeFalse();
        matched.ResolvedKey.ShouldBeNull();
        matched.HasNews.ShouldBeFalse();
    }

    [Fact]
    public void ABodyThatDiffersOnlyInWhitespaceStillMatchesItsThread() =>
        ReviewThreads.Match(Review(55, Finding("src/A.cs", 10, "first\r\n  body")), GhCli.ParseReviewThreads(Sample)).ShouldHaveSingleItem();

    [Fact]
    public void TheNextPageCursorIsReadOnlyWhenThereIsAnotherPage()
    {
        GhCli.NextThreadsCursor("{\"data\":{\"repository\":{\"pullRequest\":{\"reviewThreads\":{\"pageInfo\":{\"hasNextPage\":true,\"endCursor\":\"c1\"},\"nodes\":[]}}}}}").ShouldBe("c1");
        GhCli.NextThreadsCursor("{\"data\":{\"repository\":{\"pullRequest\":{\"reviewThreads\":{\"pageInfo\":{\"hasNextPage\":false,\"endCursor\":\"c1\"},\"nodes\":[]}}}}}").ShouldBeNull();
        GhCli.NextThreadsCursor("not json").ShouldBeNull();
    }
}
