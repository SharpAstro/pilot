using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A passing review that leaves points on a PR no flight owns starts their fixer when the verdict is posted, whatever checks and merge state say
/// (pilot #2021), and only the merge waits. In-memory git and the fake GitHub: no process starts, but for the one test marked Slow.
/// </summary>
public sealed class PointsFixerAtVerdictTests : PrFixTestsBase
{
    private const string Point = "Fine.\n\n## Not blocking\n- the title could be shorter in README.md:2\n";

    private const string Link = "https://github.com/acme/widget/actions/runs/1/job/2";

    private string[] Labels => [.. _github.Labels[7].Keys.Where(l => l.StartsWith(PilotMarks.LabelPrefix, StringComparison.Ordinal))];

    private void Checks(string status)
    {
        _github.Summary = status switch
        {
            ChoiceStatus.Failing => GhAnswers.ChecksOf(status, 1, 1, "build (linux)", Link),
            ChoiceStatus.Pending => GhAnswers.ChecksOf(status, 0, 1),
            _ => GhAnswers.ChecksOf(status, 1, 1),
        };
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/widget#7"].Head);
    }

    private async Task ReviewStartedAsync() => (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

    private async Task ApproveAsync(string report = Point) => (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "approve", report)).Error.ShouldBeNull();

    private async Task SweepsAsync(int times)
    {
        for (var i = 0; i < times; i++)
        {
            await _reviews.SweepAsync(Ct);
        }
    }

    [Theory]
    [InlineData(ChoiceStatus.Pending, "MERGEABLE")]
    [InlineData(ChoiceStatus.Failing, "MERGEABLE")]
    [InlineData(ChoiceStatus.Passing, "CONFLICTING")]
    public async Task APassWithAPointStartsOneFixerFromTheVerdictAndIsMergedOnlyOnceItsPushIsReviewedAndGreen(string checks, string mergeable)
    {
        Checks(checks);
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Mergeable = mergeable };
        await ReviewStartedAsync();

        await ApproveAsync();

        var start = Fixers.ShouldHaveSingleItem("the verdict's own pass starts it");
        Labels.ShouldBe([PilotMarks.Fixing]);
        _github.Merged.ShouldBeEmpty();
        start.Brief.Contains("reads this PR as conflicting with its base", StringComparison.OrdinalIgnoreCase).ShouldBe(mergeable == "CONFLICTING");
        start.Brief.Contains(Link, StringComparison.Ordinal).ShouldBe(checks == ChoiceStatus.Failing);

        await SweepsAsync(2);
        Fixers.ShouldHaveSingleItem();
        _github.Merged.ShouldBeEmpty("the points are not made yet");

        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Mergeable = "MERGEABLE" };
        var pushed = FixerPushes("the point");
        Checks(ChoiceStatus.Pending);
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(pushed);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        _github.Merged.ShouldBeEmpty("the push is not reviewed yet");

        await ApproveAsync(AnswersOf(Row) + "Fine.");
        _github.Merged.ShouldBeEmpty("its checks still run");

        Checks(ChoiceStatus.Passing);
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(7);
    }

    [Fact]
    public async Task APointsFixerThatEndsWithTheHeadUnmovedIsResumedOnceThenEndedAndNoOtherStartsAtThatHead()
    {
        var resumed = new List<string>();
        _reviews.ResumeFixer = (id, _, _) => { resumed.Add(id); return Task.FromResult<string?>(null); };
        Checks(ChoiceStatus.Pending);
        await ReviewStartedAsync();
        await ApproveAsync();
        var job = Row.FixerJob.ShouldNotBeNull();
        _state.PutSession(FixerSession(SessionState.Ended));

        await _reviews.SweepAsync(Ct);

        resumed.ShouldBe([job], "an idle points fixer that pushed nothing is not ended quietly");
        Labels.ShouldBe([PilotMarks.Fixing]);

        await _reviews.SweepAsync(Ct);
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        Row.Fixer.ShouldBeNull();
        Labels.ShouldBe([PilotMarks.Points]);

        Checks(ChoiceStatus.Passing);
        await SweepsAsync(4);
        Fixers.ShouldHaveSingleItem("the node starts one fixer per head");
        resumed.Count.ShouldBe(1);
        _github.Merged.ShouldBeEmpty();
        Labels.ShouldBe([PilotMarks.Points]);
    }

    [Fact]
    public async Task PointsWaitingOnAUsageLimitReadPointsNotPassed()
    {
        Checks(ChoiceStatus.Pending);
        await ReviewStartedAsync();
        _clock.Freeze();
        var outage = new TurnOutage(_state);
        _reviews.Gate = new StartGate(_state, _clock) { Outage = outage };
        outage.OpenLimit(_clock.GetUtcNow().AddHours(1), "usage limit reached", _clock.GetUtcNow());

        await ApproveAsync();
        await SweepsAsync(2);

        Fixers.ShouldBeEmpty();
        Labels.ShouldBe([PilotMarks.Points]);
    }

    [Fact]
    public async Task AFixerThatCouldNotStartReadsPointsAndALaterSweepStartsIt()
    {
        Checks(ChoiceStatus.Pending);
        await ReviewStartedAsync();
        _workers.Fail = new FlightException("claude refused the start");

        await ApproveAsync();

        Fixers.ShouldBeEmpty();
        Labels.ShouldBe([PilotMarks.Points]);
        Row.PointsFixerHead.ShouldBeNull("a start that failed is not the head's one start");

        _workers.Fail = null;
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
        Labels.ShouldBe([PilotMarks.Fixing]);
    }

    [Fact]
    public async Task AClaimedHeadGetsNoFixerAndReadsPoints()
    {
        Checks(ChoiceStatus.Pending);
        await ReviewStartedAsync();
        await ApproveAsync();
        Fixers.ShouldHaveSingleItem();

        (await Run(Verbs.ClaimPr, "acme/widget#7", "du1-author", "making it myself")).Error.ShouldBeNull();
        await SweepsAsync(3);

        Fixers.ShouldHaveSingleItem("no second fixer on a claimed head");
        Labels.ShouldBe([PilotMarks.Points]);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the authoring session's worktree is a checkout of the branch
    public async Task PointsOnABranchTheAuthoringSessionHoldsReadPoints()
    {
        var other = Path.Combine(WidgetClone, ".claude", "worktrees", "other-seven");
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "--track", "-b", "feature/seven", other, "origin/feature/seven");
        _state.PutSession(Session("someone", SessionState.Working) with { Cwd = other });
        Checks(ChoiceStatus.Pending);
        await ReviewStartedAsync();

        await ApproveAsync();
        await SweepsAsync(2);

        Fixers.ShouldBeEmpty();
        Labels.ShouldBe([PilotMarks.Points]);
    }

    [Fact]
    public async Task AChangesReviewPostedAfterTheRateLimitStartsItsFixer()
    {
        _clock.Freeze();
        await ReviewStartedAsync();
        _github.PostFails = new RateLimitedException("gh: API rate limit exceeded", _clock.GetUtcNow().AddHours(1));
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "changes", "Wrong.", "README.md:1 wrong")).Error.ShouldBeNull();
        Fixers.ShouldBeEmpty("nothing is posted yet");

        _github.PostFails = null;
        _clock.Advance(TimeSpan.FromHours(2));
        await _reviews.SweepAsync(Ct);

        _github.Posted.ShouldHaveSingleItem();
        Fixers.ShouldHaveSingleItem();
    }
}
