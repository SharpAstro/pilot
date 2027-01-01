using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #2021: pilot's PR rows say what GitHub's <c>pilot:</c> label says. The node keeps the label it wrote and puts its word on the PR row at once, and one
/// function (<see cref="PullRequestShown"/>) decides what a client shows for it. In-memory git and the fake GitHub: no process starts.
/// </summary>
public sealed class PrMarkRowTests : PrFixTestsBase
{
    private const string NotBlocking = "Fine.\n\n## Not blocking\n- the title could be shorter in README.md:2\n";

    private static PullRequestRow Ready(string? mark = null, string? review = "passed", int number = 7) => new()
    {
        Repo = "acme/widget", Number = number, Title = "A change", Url = $"https://github.com/acme/widget/pull/{number}",
        Kind = PullRequestKind.Ready, Label = "Ready", NeedsMe = true, Review = review, Mark = mark,
    };

    private static PullRequestsRow Read(params PullRequestRow[] rows) => new() { Orgs = ["acme"], ReadAt = DateTimeOffset.UnixEpoch, PullRequests = rows };

    private PullRequestRow Listed => _state.PullRequests().ShouldNotBeNull().PullRequests.Single();

    [Theory]
    [InlineData(PrMark.Fixing, "Fixing", "fixing", PullRequestKind.AwaitingCheck, false)]
    [InlineData(PrMark.Points, "Points left", "points", PullRequestKind.AwaitingCheck, false)]
    [InlineData(PrMark.Reviewing, "Reviewing", "reviewing", PullRequestKind.AwaitingCheck, false)]
    [InlineData(PrMark.Addressed, "Awaiting review", "addressed", PullRequestKind.AwaitingCheck, false)]
    [InlineData(PrMark.Changes, "Changes requested", "changes", PullRequestKind.ChangesRequested, true)]
    public void AReadyPrPilotHasNotFinishedIsNotShownAsReady(string mark, string state, string review, PullRequestKind kind, bool needsMe)
    {
        var shown = PullRequestShown.Of(Ready(mark));

        shown.State.ShouldBe(state);
        shown.Review.ShouldBe(review);
        shown.Kind.ShouldBe(kind);
        shown.NeedsMe.ShouldBe(needsMe);
        shown.Ready.ShouldBeFalse();
        shown.Held.ShouldBeTrue();
        shown.Rank.ShouldBeGreaterThan(PullRequestStates.Rank(PullRequestKind.Ready));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PrMark.Passed)]
    [InlineData(PrMark.Queued)]
    [InlineData(PrMark.Conflicts)]
    public void APassedOrUnmarkedPrReadsAsBefore(string? mark)
    {
        var shown = PullRequestShown.Of(Ready(mark));

        shown.ShouldBe(new PullRequestShown(PullRequestKind.Ready, "Ready", "passed", NeedsMe: true, Held: false));
    }

    [Fact]
    public void AMarkOnAPrThatIsNotReadyKeepsGitHubsStateAndSaysItsOwnWordInTheReviewColumn()
    {
        var shown = PullRequestShown.Of(Ready(PrMark.Fixing) with { Kind = PullRequestKind.Conflicts, Label = "Conflicts" });

        shown.State.ShouldBe("Conflicts");
        shown.Kind.ShouldBe(PullRequestKind.Conflicts);
        shown.NeedsMe.ShouldBeTrue();
        shown.Review.ShouldBe("fixing");
        PullRequestReview.Word(PrMark.Points).ShouldBe("points left");
    }

    [Fact]
    public void TheCountsTheOrderAndNeedsMeReadTheShownRow()
    {
        var read = Read(Ready(PrMark.Fixing, number: 1), Ready(PrMark.Passed, number: 2), Ready(PrMark.Changes, number: 3));

        read.Summary().ShouldBe("3 open · 1 ready · 1 changes requested");
        read.Groups().Single().PullRequests.Select(p => p.Number).ShouldBe([2, 3, 1]);
        read.Groups(needsMeOnly: true).Single().PullRequests.Select(p => p.Number).ShouldBe([2, 3]);
    }

    [Fact]
    public void ARowFromAnOlderNodeHasNoMarkAndReadsAsToday()
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(Ready(PrMark.Fixing), PilotJsonContext.Default.PullRequestRow)).ShouldNotBeNull().AsObject();
        json.Remove("mark").ShouldBeTrue();

        var older = JsonSerializer.Deserialize(json.ToJsonString(), PilotJsonContext.Default.PullRequestRow).ShouldNotBeNull();

        older.Mark.ShouldBeNull();
        PullRequestShown.Of(older).ShouldBe(new PullRequestShown(PullRequestKind.Ready, "Ready", "passed", NeedsMe: true, Held: false));
    }

    [Fact]
    public void TheCliListSaysTheMarksWord()
    {
        var read = Read(Ready(PrMark.Fixing), Ready(PrMark.Points, review: null, number: 8));

        var plain = PullRequestsMarkdown.Plain(read, needsMe: false, DateTimeOffset.UnixEpoch);
        plain.ShouldContain("#7 A change  Fixing  review fixing");
        plain.ShouldContain("#8 A change  Points left  review points left");
        var markdown = PullRequestsMarkdown.Build(read, needsMe: false, DateTimeOffset.UnixEpoch);
        markdown.ShouldContain("| Fixing |");
        markdown.ShouldContain("| points left |");
        markdown.ShouldNotContain("| Ready |");
    }

    [Fact]
    public void ARowWithNoReviewHereTakesTheLabelGitHubGave()
    {
        _state.PutPullRequests(Read(Ready() with { Labels = [PilotMarks.Priority, PilotMarks.Fixing] }));

        Listed.Mark.ShouldBe(PrMark.Fixing);
    }

    [Fact]
    public void TheNodesLabelWordsAreTheOnesTheRowReads()
    {
        foreach (var label in new[] { PilotMarks.Reviewing, PilotMarks.Changes, PilotMarks.Passed, PilotMarks.Fixing, PilotMarks.Points, PilotMarks.Addressed, PilotMarks.Conflicts, PilotMarks.Queued })
        {
            PrMark.Of(label).ShouldNotBeNull(label);
        }
        PrMark.Of(PilotMarks.ReadFromPeople).ShouldBeNull();
    }

    [Fact]
    public async Task TheLabelTheNodeWritesIsOnThePrRowAtOnceAndWinsOverAnOlderReadUntilTheHeadMoves()
    {
        var head = _github.Prs["acme/widget#7"].Head;
        var read = Read(Ready(review: null) with { HeadSha = head, Labels = [PilotMarks.Passed] });
        _state.PutPullRequests(read);
        _github.Queue = GhAnswers.MergeQueue("idle", head);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        // Nothing is written yet, so the label GitHub gave stands.
        Listed.Mark.ShouldBe(PrMark.Passed);

        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "approve", NotBlocking)).Error.ShouldBeNull();

        Listed.Mark.ShouldBe(PrMark.Fixing);
        Row.MarkLabel.ShouldBe(PilotMarks.Fixing);
        // A read that still carries the older label does not undo what the node wrote for this head.
        _state.PutPullRequests(read with { ReadAt = read.ReadAt.AddMinutes(5) });
        Listed.Mark.ShouldBe(PrMark.Fixing);
        // Past the head it was written for, GitHub's label is the word again.
        _state.PutPullRequests(read with { ReadAt = read.ReadAt.AddMinutes(10), PullRequests = [read.PullRequests[0] with { HeadSha = "pushed" }] });
        Listed.Mark.ShouldBe(PrMark.Passed);
    }
}
