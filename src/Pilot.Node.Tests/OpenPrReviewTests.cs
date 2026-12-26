using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The review of every open PR head in a repo whose pilot-review property is open-prs (pilot #270): in memory, over the PrRecheck tests' fakes (gh, workers,
/// fleet, git model); one look of the watch is a call of <see cref="OpenPrReviews.Looked"/> with the PR rows it would hand over, but where the test is about whose read it is. Nothing runs a real process,
/// asks the network or waits on the wall clock.
/// </summary>
public sealed class OpenPrReviewTests : PrRecheckTestsBase
{
    private readonly PullRequestWatch _watch;
    private readonly OpenPrReviews _open;

    public OpenPrReviewTests()
    {
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1", RepoRootsGiven: [Roots]);
        _github.RepoProperties["acme/widget"] = new Dictionary<string, string> { ["pilot-review"] = "open-prs" };
        _watch = new PullRequestWatch(_state, new RepoCatalog(_state, options), _github, TimeProvider.System) { Machine = options.Machine, Fleet = _fleet };
        _open = new OpenPrReviews(_state, _github, _reviews, TimeProvider.System, _watch) { Fleet = _fleet };
    }

    private PullRequestRow Row(Func<PullRequestRow, PullRequestRow>? shape = null, string? head = null)
    {
        var row = new PullRequestRow
        {
            Repo = "acme/widget",
            Number = 7,
            Title = "PR 7",
            Url = "https://github.com/acme/widget/pull/7",
            Author = "ada",
            Head = "feature/seven",
            HeadSha = head ?? _head,
            Fork = false,
            Kind = PullRequestKind.ChecksRunning,
            Label = "Checks running",
        };
        return shape?.Invoke(row) ?? row;
    }

    private async Task LookAtAsync(params PullRequestRow[] rows)
    {
        _open.Looked(["acme/widget"], rows);
        await _open.WhenIdleAsync();
    }

    private string[] OpenCards(string kind) => [.. _state.Cards().Where(c => c.Kind == kind).Select(c => c.Title)];

    [Fact]
    public async Task ANewPrInAnOpenPrsRepoHasAReviewingRowAndThePendingStatusAfterOneLook()
    {
        await LookAtAsync(Row());

        var review = Review().ShouldNotBeNull();
        (review.State, review.Head).ShouldBe((PrReviewState.Reviewing, _head));
        _github.Statuses.ShouldContain(s => s.Sha == _head && s.State == "pending" && s.Description == "reviewing");
        _workers.Started.ShouldHaveSingleItem();
        OpenCards(OpenPrReviews.StartedKind).ShouldHaveSingleItem().ShouldBe($"Review of widget#7 at {_head[..CommitRefs.ShortLength]} started: a new PR");
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou);
    }

    [Fact]
    public async Task APushStartsAFreshReviewAndEndsTheOlderOneWithItsCardsSupersededByThePush()
    {
        await LookAtAsync(Row());
        var first = Review().ShouldNotBeNull();
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.PrVerdict, Target = "pr/acme/widget#7", Args = ["comment", "Fine."], Who = first.Reviewer }, Ct)).Error.ShouldBeNull();
        var ready = _state.Cards(openOnly: true).Single(c => c.Kind == PrReviews.ReadyKind);

        var (pushed, _) = OwnBranch(touchesReadme: false, mainEditsReadme: false);
        await LookAtAsync(Row(head: pushed));

        var second = Review().ShouldNotBeNull();
        (second.State, second.Head).ShouldBe((PrReviewState.Reviewing, pushed));
        _workers.Started.Count.ShouldBe(2);
        _state.Cards().Single(c => c.Id == ready.Id).Outcome.ShouldNotBeNull().ShouldContain("superseded");
        _state.Cards().Single(c => c.Id == ready.Id).Outcome.ShouldNotBeNull().ShouldContain($"push to {pushed[..CommitRefs.ShortLength]}");
        OpenCards(OpenPrReviews.StartedKind).ShouldContain($"Review of widget#7 at {pushed[..CommitRefs.ShortLength]} started: a push after a review at {_head[..CommitRefs.ShortLength]}");
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("skip-review")]
    [InlineData("flight-branch")]
    [InlineData("flight-row")]
    [InlineData("fork")]
    [InlineData("has-status")]
    public async Task AnySkippedPrGetsNoReviewAndCostsNoStartAndNoRead(string skip)
    {
        var row = skip switch
        {
            "draft" => Row(r => r with { Draft = true }),
            "skip-review" => Row(r => r with { Labels = [PilotMarks.SkipReview] }),
            "flight-branch" => Row(r => r with { Head = "flight/xyz1" }),
            "flight-row" => Row(r => r with { Flight = "XYZ1" }),
            "fork" => Row(r => r with { Fork = true }),
            _ => Row(r => r with { Review = PullRequestReview.Passed }),
        };

        await LookAtAsync(row);

        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
        _github.RepoPropertiesRead.ShouldBe(0);
    }

    [Fact]
    public async Task APrOfThisNodesFlightGetsNoReview()
    {
        _state.PutFlight(Flight("XYZ1", own: true));

        await LookAtAsync(Row());

        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("flights")]
    [InlineData("off")]
    [InlineData("unset")]
    [InlineData("unreadable")]
    [InlineData("outside-an-org")]
    public async Task EveryPrOfARepoWhoseModeIsNotOpenPrsGetsNoReview(string mode)
    {
        switch (mode)
        {
            case "flights":
            case "off":
                _github.RepoProperties["acme/widget"] = new Dictionary<string, string> { ["pilot-review"] = mode };
                break;
            case "unset":
                _github.RepoProperties["acme/widget"] = new Dictionary<string, string> { ["team"] = "x" };
                break;
            case "unreadable":
                _github.RepoPropertiesFail = new FlightException("gh could not say");
                break;
            default:
                _github.RepoProperties.Clear();
                break;
        }

        await LookAtAsync(Row());

        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
        OpenCards(OpenPrReviews.StartedKind).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheModeIsReadOnceForAllThePrsOfALook()
    {
        await LookAtAsync(Row(), Row(r => r with { Number = 8, Draft = false, HeadSha = "b".PadRight(40, 'b') }));

        _github.RepoPropertiesRead.ShouldBe(1);
    }

    [Fact]
    public async Task AHeadThisNodeHoldsAReviewOfOrAlreadyTriedIsNotStartedAgain()
    {
        await LookAtAsync(Row());
        await LookAtAsync(Row());
        await LookAtAsync(Row());
        _workers.Started.ShouldHaveSingleItem();

        // Its review is over; the head has been reviewed and is still this node's, so a later look leaves it be.
        var review = Review().ShouldNotBeNull();
        _state.PutPrReview(review with { State = PrReviewState.Closed });
        await LookAtAsync(Row());
        _workers.Started.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARefusedStartRaisesOneCardForTheHeadNotOnePerLook()
    {
        _github.Prs["acme/widget#7"] = Pr("CLOSED");

        await LookAtAsync(Row());
        await LookAtAsync(Row());
        await LookAtAsync(Row());

        _workers.Started.ShouldBeEmpty();
        Review().ShouldBeNull();
        var failed = _state.Cards(openOnly: true).Where(c => c.Kind == OpenPrReviews.FailedKind).ShouldHaveSingleItem();
        (failed.Bin, failed.Title).ShouldBe((CardBin.ForYou, $"The review of widget#7 at {_head[..CommitRefs.ShortLength]} could not start"));
    }

    [Fact]
    public async Task ALiveFixersPushIsLeftToTheFixerPath()
    {
        await LookAtAsync(Row());
        var review = Review().ShouldNotBeNull();
        _state.PutPrReview(review with { Fixer = "du1-fix-widget-7", FixerJob = "job-1" });
        var (pushed, _) = OwnBranch(touchesReadme: false, mainEditsReadme: false);

        await LookAtAsync(Row(head: pushed));

        _workers.Started.ShouldHaveSingleItem();
        Review().ShouldNotBeNull().Head.ShouldBe(_head);
    }

    [Fact]
    public async Task ADraftThisNodesChangesVerdictMadeIsReviewedAfterAPersonsPush()
    {
        await LookAtAsync(Row());
        var review = Review().ShouldNotBeNull();
        _state.PutPrReview(review with { State = PrReviewState.Closed, Verdict = "changes" });
        var (pushed, _) = OwnBranch(touchesReadme: false, mainEditsReadme: false);

        await LookAtAsync(Row(r => r with { Draft = true }, head: pushed));

        Review().ShouldNotBeNull().Head.ShouldBe(pushed);
        _workers.Started.Count.ShouldBe(2);
    }

    /// <summary>Whoever the peer's row says read the repo: its own read, or this node's come back to it.</summary>
    [Theory]
    [InlineData("SE1")]
    [InlineData("DU1")]
    public async Task ARepoTakenFromAPeersReadIsLeftToThatPeer(string readBy)
    {
        // A repo the watch tracks.
        File.WriteAllText(Path.Combine(WidgetClone, RepoCatalog.MarkerFile), "rules");
        var now = DateTimeOffset.UtcNow;
        _fleet.Peers.Add(new Peer("se1.local:47731") { PullRequests = new PullRequestsRow { ReadAt = now, PullRequests = [Row()], RepoReads = [new PullRequestRepoRead("acme/widget", now, readBy)] } });

        (await _watch.ReadOnPaceAsync(Ct)).ShouldNotBeNull().PullRequests.ShouldHaveSingleItem();
        await _open.WhenIdleAsync();

        _github.Searches.ShouldBeEmpty("the peer's read was taken");
        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
        _github.RepoPropertiesRead.ShouldBe(0);

        // Read by this node itself, the same PR gets its review.
        _fleet.Peers.Clear();
        _github.PutPullRequest(Row());
        await _watch.ReadOnPaceAsync(Ct);
        await _open.WhenIdleAsync();

        _github.Searches.Count.ShouldBe(1);
        Review().ShouldNotBeNull().Head.ShouldBe(_head);
    }

    [Fact]
    public async Task APrAGrantedPeerHoldsAFlightOnOrAReviewOfIsLeftToThatPeer()
    {
        _fleet.Peers.Add(new Peer("se1.local:47731") { Flights = [Flight("SEF1", own: false)] });
        await LookAtAsync(Row());
        Review().ShouldBeNull();

        var held = new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Url = "https://github.com/acme/widget/pull/7", Base = "main", Head = "c".PadRight(40, 'c'),
            ClonePath = "/c", Worktree = "/w", Reviewer = "se1-review-widget-7", State = PrReviewState.Reviewing, StartedAt = DateTimeOffset.UtcNow,
        };
        _fleet.Peers.Clear();
        _fleet.Peers.Add(new Peer("se1.local:47731") { PrReviews = [held] });
        await LookAtAsync(Row());

        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task APeerThatDoesNotAnswerHoldsNothing()
    {
        _fleet.Peers.Add(new Peer("se1.local:47731") { Unreachable = true });

        await LookAtAsync(Row());

        Review().ShouldNotBeNull().State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task AStartTheGateHoldsWaitsAndStartsInTurn()
    {
        var resets = DateTimeOffset.UtcNow + TimeSpan.FromHours(1);
        void Read(double used) => _state.PutUsage(new UsageRow { ReadAt = DateTimeOffset.UtcNow, FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = resets } }, authoritative: true);
        Read(95);

        await LookAtAsync(Row());
        await LookAtAsync(Row());

        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
        OpenCards(OpenPrReviews.WaitsKind).ShouldHaveSingleItem().ShouldStartWith("The review of widget#7 waits to start: ");

        Read(10);
        await LookAtAsync(Row());

        Review().ShouldNotBeNull().Head.ShouldBe(_head);
        _workers.Started.ShouldHaveSingleItem();
    }
}
