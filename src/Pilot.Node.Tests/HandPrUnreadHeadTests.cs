using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A head of a hand PR that no review has read is reviewed, whoever pushed it (pilot #2022): a move by the base carries no pass that still has
/// points to make, and a push after a changes verdict with no fixer is reviewed by a sweep, once per head.
/// </summary>
public sealed class HandPrUnreadHeadTests : PrReviewTestsBase
{
    private const string Widget = "acme/widget";

    private static RoleModels NodeModels() => new(new NodeSettings { MergeMethod = "squash" });

    private string Work => Path.Combine(_root, "work-widget");

    private string Git(params string[] args) => PrOrigins.Git(Work, args);

    private void HeadIs(string head) => _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Head = head };

    private string CodePushed() => PrOrigins.Push(Work, 7, "more code");

    private int Started => _workers.Started.Count;

    /// <summary>main moves on, and the PR's head becomes a merge of main into it: GitHub's update branch.</summary>
    private string BaseMergedIn()
    {
        var prHead = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "base-moves", $"{prHead}~1");
        File.WriteAllText(Path.Combine(Work, "base.txt"), "the base moves on\n");
        Git("add", ".");
        Git("-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "main moves on");
        Git("push", "-q", "-f", "origin", "HEAD:refs/heads/main");
        Git("checkout", "-q", "-b", "pr-head", prHead);
        Git("-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "-q", "--no-edit", "base-moves");
        Git("push", "-q", "-f", "origin", "HEAD:refs/pull/7/head");
        return Git("rev-parse", "HEAD");
    }

    /// <summary>The PR watch lists PR 7 open at <paramref name="head"/>.</summary>
    private PullRequestRow Listed(string head, params string[] labels)
    {
        var row = new PullRequestRow { Repo = Widget, Number = 7, Title = "t", Url = "https://github.com/acme/widget/pull/7", Kind = PullRequestKind.Ready, Label = "Ready", HeadSha = head, Labels = labels };
        _state.PutPullRequests(new PullRequestsRow { Orgs = ["acme"], ReadAt = _clock.GetUtcNow(), PullRequests = [row], RepoReads = [new PullRequestRepoRead(Widget, _clock.GetUtcNow(), "DU1")] });
        return row;
    }

    [Fact]
    public async Task ABaseTakenInDoesNotCarryAPassWithPointsStillToMakeAndTheNewHeadIsReviewed()
    {
        _reviews.Models = NodeModels();
        _github.Login = "ada";
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);
        (await Run(Verbs.ReviewPr, "pr/acme/widget#7", "controller")).Error.ShouldBeNull();
        _workers.Fail = new FlightException("claude refused to start");
        (await Run(Verbs.PrVerdict, "pr/acme/widget#7", Row(Widget, 7).Reviewer, "approve", "Fine.", "README.md:1 a nit")).Error.ShouldBeNull();
        Row(Widget, 7).Fixer.ShouldBeNull();
        _workers.Fail = null;
        var started = Started;
        var moved = BaseMergedIn();
        HeadIs(moved);

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.HeadCarriedKind);
        Started.ShouldBe(started + 1);
        (Row(Widget, 7).Head, Row(Widget, 7).State).ShouldBe((moved, PrReviewState.Reviewing));
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABaseTakenInStillCarriesAPassWithNothingLeftToMake()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var started = Started;
        var moved = BaseMergedIn();
        HeadIs(moved);

        await _reviews.SweepAsync(Ct);

        Started.ShouldBe(started);
        Row(Widget, 7).Head.ShouldBe(moved);
        _github.Statuses.ShouldContain(s => s.Sha == moved && s.Description.Contains($"carried to {CommitRefs.Short(moved)}") && s.Description.Contains(CommitRefs.Short(_widgetHead)));
    }

    /// <summary>A changes verdict on someone else's PR starts no fixer by itself.</summary>
    private async Task ChangesWithNoFixerAsync()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("changes", checks: ChoiceStatus.Pending, login: "bob");
        Row(Widget, 7).Fixer.ShouldBeNull();
    }

    [Fact]
    public async Task AnAuthorsPushAfterAChangesVerdictIsReviewedOncePerHead()
    {
        await ChangesWithNoFixerAsync();
        var started = Started;
        var moved = CodePushed();
        HeadIs(moved);
        Listed(moved);

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Started.ShouldBe(started + 1);
        (Row(Widget, 7).Head, Row(Widget, 7).State).ShouldBe((moved, PrReviewState.Reviewing));

        // While that review runs a further push waits; the next sweep after its verdict takes the newest head.
        var newest = CodePushed();
        HeadIs(newest);
        Listed(newest);
        await _reviews.SweepAsync(Ct);
        Started.ShouldBe(started + 1);
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("flight")]
    [InlineData("skip-review")]
    [InlineData("listed-the-same")]
    public async Task AnAuthorsPushIsNotReviewed(string why)
    {
        await ChangesWithNoFixerAsync();
        var started = Started;
        var moved = CodePushed();
        HeadIs(moved);
        if (why == "fork")
        {
            _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Fork = true };
        }
        if (why == "flight")
        {
            _state.PutFlight(new FlightRow
            {
                Code = "PIL7", Title = "t", Issue = 7, Repo = "widget", RepoPath = WidgetClone, Branch = "flight/pil7", Base = "origin/main",
                State = FlightState.Flying, Worktree = WidgetClone, CreatedAt = _clock.GetUtcNow(), PullRequest = 7, PullRequestUrl = "https://github.com/acme/widget/pull/7",
            });
        }
        Listed(why == "listed-the-same" ? _widgetHead : moved, why == "skip-review" ? [PilotMarks.SkipReview] : []);

        await _reviews.SweepAsync(Ct);

        Started.ShouldBe(started);
        Row(Widget, 7).Head.ShouldBe(_widgetHead);
    }

    [Fact]
    public async Task AnAuthorsPushInAnUntrackedRepoIsNotReviewed()
    {
        _reviews.Models = NodeModels();
        _github.Login = "bob";
        (await Run(Verbs.ReviewPr, "pr/acme/gadget#9", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, "pr/acme/gadget#9", Row("acme/gadget", 9).Reviewer, "changes", "No.")).Error.ShouldBeNull();
        var started = Started;
        var moved = new string('c', 40);
        _github.Prs["acme/gadget#9"] = _github.Prs["acme/gadget#9"] with { Head = moved };
        _state.PutPullRequests(new PullRequestsRow
        {
            Orgs = ["acme"], ReadAt = _clock.GetUtcNow(),
            PullRequests = [new PullRequestRow { Repo = "acme/gadget", Number = 9, Title = "t", Url = "https://github.com/acme/gadget/pull/9", Kind = PullRequestKind.Ready, Label = "Ready", HeadSha = moved }],
            RepoReads = [new PullRequestRepoRead("acme/gadget", _clock.GetUtcNow(), "DU1")],
        });

        await _reviews.SweepAsync(Ct);

        Started.ShouldBe(started);
    }

    [Fact]
    public async Task OpenPrReviewsAndTheSweepStartOneReviewOfOneHead()
    {
        _github.RepoProperties[Widget] = new Dictionary<string, string> { ["pilot-review"] = "open-prs" };
        var open = new OpenPrReviews(_state, _github, _reviews, _clock);
        await ChangesWithNoFixerAsync();
        var started = Started;
        var moved = CodePushed();
        HeadIs(moved);
        var row = Listed(moved) with { Head = "feature/seven", Fork = false, Author = "ada" };

        open.Looked([Widget], [row]);
        await open.WhenIdleAsync();
        await _reviews.SweepAsync(Ct);
        open.Looked([Widget], [row]);
        await open.WhenIdleAsync();

        Started.ShouldBe(started + 1);
    }
}
