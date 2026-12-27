using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A passed hand PR whose head moved never waits on a note alone (pilot #1776): a move by its base only (GitHub's update-branch, the case of
/// PR #1874) carries the pass to the new head, as a flight's does; any other move starts the review of the new head by itself. A PR from a
/// fork is the person's, whatever its head does.
/// </summary>
public sealed class HandPrMovedHeadTests : PrReviewTestsBase
{
    private const string Widget = "acme/widget";

    private static RoleModels NodeModels() => new(new NodeSettings { MergeMethod = "squash" });

    private string Work => Path.Combine(_root, "work-widget");

    private string Git(params string[] args) => PrOrigins.Git(Work, args);

    private void Green() => _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);

    private void HeadIs(string head) => _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Head = head };

    /// <summary>main moves on, and the PR's head becomes a merge of main into it, pushed to refs/pull/7/head: GitHub's update branch.</summary>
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

    /// <summary>A commit of code on the PR, pushed to refs/pull/7/head.</summary>
    private string CodePushed() => PrOrigins.Push(Work, 7, "more code");

    /// <summary>A commit of one file on the PR, pushed to refs/pull/7/head.</summary>
    private string Pushed(string file, string text)
    {
        var path = Path.Combine(Work, file);
        Directory.CreateDirectory(PathFolder.Of(path));
        File.WriteAllText(path, text);
        Git("add", ".");
        Git("-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "one more");
        Git("push", "-q", "-f", "origin", "HEAD:refs/pull/7/head");
        return Git("rev-parse", "HEAD");
    }

    private int Started() => _workers.Started.Count;

    [Fact]
    public async Task TheBaseMergedIntoAPassedPrCarriesThePassSetsTheStatusStartsNoReviewerAndQueuesOnceGreen()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var started = Started();
        var moved = BaseMergedIn();
        HeadIs(moved);
        _github.Queue = GhAnswers.MergeQueue("idle", moved);

        // The new head's checks are still running: the pass is carried, nothing is queued yet.
        await _reviews.SweepAsync(Ct);
        var row = Row(Widget, 7);
        row.Head.ShouldBe(moved);
        row.QueueNote.ShouldBeNull();
        _github.Merged.ShouldBeEmpty();
        _github.Statuses.ShouldContain(s => s.Sha == moved && s.State == "success" && s.Description.Contains("carried") && s.Description.Contains(CommitRefs.Short(_widgetHead)));
        _state.Cards().ShouldContain(c => c.Kind == PrReviews.HeadCarriedKind && c.Bin == CardBin.Handled);

        Green();
        await _reviews.SweepAsync(Ct);
        _github.Merged.ShouldBe([(7, moved, "squash")]);
        Started().ShouldBe(started);
    }

    /// <summary>The clone says that main moved on and came in, and GitHub that main is where it was: what came in is nobody's base, and is read.</summary>
    [Fact]
    public async Task AHeadThatTookInWhatGitHubDoesNotCallItsBaseIsReviewedAgain()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var started = Started();
        var main = PrOrigins.Git(WidgetClone, "rev-parse", "refs/remotes/origin/main");
        _github.TipOf = _ => main;
        var moved = BaseMergedIn();
        HeadIs(moved);

        await _reviews.SweepAsync(Ct);

        Started().ShouldBe(started + 1);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.HeadCarriedKind);
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACarriedPassClosesTheOldHeadsCardsAndLetsTheSixHourCardRingForTheNewHead()
    {
        _reviews.Models = NodeModels();
        _github.Queues = true;
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Mergeable = "CONFLICTING" };
        await ReviewedWidget("approve");
        _clock.Advance(PrReviews.WaitEscalateAfter + TimeSpan.FromMinutes(1));
        await _reviews.SweepAsync(Ct);
        var wait = _state.Cards().Single(c => c.Kind == PrReviews.WaitKind);
        Row(Widget, 7).Raised.ShouldContain(PrReviews.WaitKind);

        var moved = BaseMergedIn();
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Head = moved, Mergeable = "CONFLICTING" };
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);

        _state.Cards().Single(c => c.Id == wait.Id).State.ShouldBe(CardState.Closed);
        var row = Row(Widget, 7);
        row.Head.ShouldBe(moved);
        row.Raised.ShouldNotContain(PrReviews.WaitKind);
        Started().ShouldBe(1);
    }

    [Fact]
    public async Task TheSameWhenTheReviewHadTheNoteItsChecksFailFromTheOldHead()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Failing);
        Row(Widget, 7).QueueNote.ShouldNotBeNull().ShouldContain("its checks fail");
        var started = Started();
        var moved = BaseMergedIn();
        HeadIs(moved);
        Green();
        _github.Queue = GhAnswers.MergeQueue("idle", moved);
        // The PR watch lists the PR open at the new head: the decided review is looked at again, GitHub's own read confirms it.
        _state.PutPullRequests(new PullRequestsRow
        {
            Orgs = ["acme"], ReadAt = _clock.GetUtcNow(),
            PullRequests = [new PullRequestRow { Repo = Widget, Number = 7, Title = "t", Url = "https://github.com/acme/widget/pull/7", Kind = PullRequestKind.Ready, Label = "Ready", HeadSha = moved }],
            RepoReads = [new PullRequestRepoRead(Widget, _clock.GetUtcNow(), "DU1")],
        });

        await _reviews.SweepAsync(Ct);

        Row(Widget, 7).Head.ShouldBe(moved);
        _github.Merged.ShouldBe([(7, moved, "squash")]);
        Started().ShouldBe(started);
    }

    [Fact]
    public async Task ADecidedReviewWhoseHeadGitHubDeniesMovedKeepsItsNoteAndIsAskedOncePerListedHead()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Failing);
        var note = Row(Widget, 7).QueueNote;
        var listed = new string('b', 40);
        _state.PutPullRequests(new PullRequestsRow
        {
            Orgs = ["acme"], ReadAt = _clock.GetUtcNow(),
            PullRequests = [new PullRequestRow { Repo = Widget, Number = 7, Title = "t", Url = "https://github.com/acme/widget/pull/7", Kind = PullRequestKind.Ready, Label = "Ready", HeadSha = listed }],
            RepoReads = [new PullRequestRepoRead(Widget, _clock.GetUtcNow(), "DU1")],
        });
        Green();
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Row(Widget, 7).QueueNote.ShouldBe(note);
        _github.Merged.ShouldBeEmpty();
        Started().ShouldBe(1);
    }

    [Fact]
    public async Task ANewCommitOfCodeStartsExactlyOneReviewOfTheNewHeadAndQueuesNothingBeforeItsVerdict()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var started = Started();
        var moved = CodePushed();
        HeadIs(moved);
        _github.Queue = GhAnswers.MergeQueue("idle", moved);
        Green();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Started().ShouldBe(started + 1);
        var row = Row(Widget, 7);
        row.Head.ShouldBe(moved);
        row.State.ShouldBe(PrReviewState.Reviewing);
        _github.Merged.ShouldBeEmpty();
    }

    // What the commit changes is told by its files' content: the name of one, or what .gitattributes says of it, makes no change look like none.
    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("src/\u00dcberzug.cs")]
    [InlineData("CLAUDE.md")]
    [InlineData(".claude/skills/release/SKILL.md")]
    [InlineData("marked.cs")]
    public async Task ACommitOfCodeIsReviewedWhateverItsFileIsCalled(string file)
    {
        RealGit();
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var started = Started();
        File.WriteAllText(Path.Combine(Work, ".gitattributes"), "marked.cs -diff\n");
        var moved = Pushed(file, "something new\n");
        HeadIs(moved);
        _github.Queue = GhAnswers.MergeQueue("idle", moved);
        Green();

        await _reviews.SweepAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        Started().ShouldBe(started + 1);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.HeadCarriedKind);
    }

    // A PR from a fork is the person's: its pass goes with no other head, not even one that only took its base in.
    [Theory]
    [InlineData(null)]
    [InlineData("README.md")]
    [InlineData("src/More.cs")]
    public async Task AForksHeadThatMovedIsNeitherCarriedNorReviewedNorMerged(string? pushed)
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var started = Started();
        var moved = pushed is null ? BaseMergedIn() : Pushed(pushed, "something new\n");
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Head = moved, Fork = true };
        _github.Queue = GhAnswers.MergeQueue("idle", moved);
        Green();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        Started().ShouldBe(started);
        Row(Widget, 7).Head.ShouldBe(_widgetHead);
        Row(Widget, 7).QueueNote.ShouldNotBeNull().ShouldContain("newer than the review");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.HeadCarriedKind);
    }

    // One that passed before the node left them to the person: its merge is offered, and made when the person presses it.
    [Fact]
    public async Task AForksPrThatPassedIsThePersonsToMerge()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Fork = true };
        _github.Queue = GhAnswers.MergeQueue("idle", _widgetHead);
        Green();

        await _reviews.SweepAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.MergeKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("a PR from a fork");
        var merge = card.Choices.ShouldHaveSingleItem();
        (await Run(merge.Verb, merge.Target, "controller", [.. merge.Args])).Error.ShouldBeNull();
        _github.Merged.ShouldHaveSingleItem().Head.ShouldBe(_widgetHead);
    }

    [Theory]
    [InlineData(Verbs.ReviewPr)]
    [InlineData(Verbs.FixPr)]
    public async Task NoSessionOfTheNodesWorksOnAForksPr(string verb)
    {
        _reviews.Models = NodeModels();
        if (verb == Verbs.FixPr)
        {
            await ReviewedWidget("changes", checks: ChoiceStatus.Pending, login: "bob");
        }
        var started = Started();
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Fork = true };

        var asked = await Run(verb, "pr/acme/widget#7", "controller");

        asked.Error.ShouldNotBeNull().ShouldContain("comes from a fork");
        Started().ShouldBe(started);
    }

    // The node works on branches of the person's own repos: a clone of somebody else's here makes theirs no such repo.
    [Fact]
    public async Task NoReviewStartsInARepoThatThePersonMayNotPushTo()
    {
        _reviews.Models = NodeModels();
        _github.OthersRepos.Add(Widget);

        var asked = await Run(Verbs.ReviewPr, "pr/acme/widget#7", "controller");

        asked.Error.ShouldNotBeNull().ShouldContain("may not push to");
        Started().ShouldBe(0);
        _state.PrReviews().ShouldBeEmpty();
    }

    /// <summary>The PR goes into <paramref name="branch"/> now, a branch of origin's at <paramref name="commit"/>.</summary>
    private void PointedAt(string branch, string commit)
    {
        Git("push", "-q", "-f", "origin", $"{commit}:refs/heads/{branch}");
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Base = branch };
    }

    // Into a base that lacks what its own base had, the PR brings that as well, and nobody read it there.
    [Fact]
    public async Task APassedPrPointedAtABaseWhereItBringsMoreIsReviewedAgain()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var moved = BaseMergedIn();
        HeadIs(moved);
        await _reviews.SweepAsync(Ct);
        Row(Widget, 7).Head.ShouldBe(moved);
        var started = Started();
        PointedAt("stable", Git("rev-parse", $"{_widgetHead}~1"));
        _github.Queue = GhAnswers.MergeQueue("idle", moved);
        Green();

        (await Run(Verbs.Merge, "pr/acme/widget#7", "controller", moved)).Error.ShouldNotBeNull().ShouldContain("goes into stable now");
        await _reviews.SweepAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        Started().ShouldBe(started + 1);
        Row(Widget, 7).Base.ShouldBe("stable");
        Row(Widget, 7).State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task APassedPrPointedAtABaseWhereItBringsTheVerySameKeepsItsPass()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var started = Started();
        PointedAt("stable", Git("rev-parse", $"{_widgetHead}~1"));
        Green();

        await _reviews.SweepAsync(Ct);

        Started().ShouldBe(started);
        Row(Widget, 7).Base.ShouldBe("stable");
        _github.Merged.ShouldHaveSingleItem().Head.ShouldBe(_widgetHead);
    }

    // What a session merges has passed its review at that head; the person may go past what the review asked for.
    [Theory]
    [InlineData("changes")]
    [InlineData("approve")]
    public async Task ASessionMergesAPrThatPassedAndNoOther(string verdict)
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget(verdict, checks: ChoiceStatus.Pending, login: "bob");

        var merge = await _reviews.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = "pr/acme/widget#7", Args = [_widgetHead], Who = "du1-helper", Agent = true, Autopilot = true }, Ct);

        if (verdict == "approve")
        {
            merge.Error.ShouldBeNull();
            _github.Merged.ShouldHaveSingleItem().Head.ShouldBe(_widgetHead);
        }
        else
        {
            merge.Error.ShouldNotBeNull().ShouldContain("no passed review");
            _github.Merged.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AReviewWithADesignQuestionIsNotCarriedItsNewHeadIsReviewedAfresh()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("comment", checks: ChoiceStatus.Pending);
        var row = Row(Widget, 7);
        _state.UpdatePrReview(row, r => r with { Findings = [new PrFinding { Path = "README.md", Line = 1, Body = "design: should this be a service?" }], DesignAnswer = "Keep it a library" });
        var started = Started();
        var moved = BaseMergedIn();
        HeadIs(moved);
        Green();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.HeadCarriedKind);
        Started().ShouldBe(started + 1);
        Row(Widget, 7).State.ShouldBe(PrReviewState.Reviewing);
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReviewWithAFixerOnItIsNeitherCarriedNorStartedAgain()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var row = Row(Widget, 7);
        _state.UpdatePrReview(row, r => r with { Fixer = "du1-fix-widget-7", FixerJob = "job-fix" });
        var started = Started();
        var moved = BaseMergedIn();
        HeadIs(moved);
        Green();

        await _reviews.QueueWhenGreenAsync(Row(Widget, 7), Ct, mayStart: true);

        Row(Widget, 7).Head.ShouldBe(_widgetHead);
        Row(Widget, 7).QueueNote.ShouldBeNull();
        Started().ShouldBe(started);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.HeadCarriedKind);
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReviewStartThatFailsIsTriedAgainAndReachesTheSixHourCard()
    {
        _reviews.Models = NodeModels();
        await ReviewedWidget("approve", checks: ChoiceStatus.Pending);
        var moved = CodePushed();
        HeadIs(moved);
        Green();
        _workers.Fail = new FlightException("claude refused to start");

        await _reviews.SweepAsync(Ct);
        var row = Row(Widget, 7);
        row.WaitingFor.ShouldNotBeNull();
        row.QueueNote.ShouldNotBeNull().ShouldContain("claude refused to start");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.WaitKind);

        // Tried again at each look, and the person hears once after six hours.
        _clock.Advance(PrReviews.WaitEscalateAfter - TimeSpan.FromMinutes(5));
        await _reviews.SweepAsync(Ct);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.WaitKind);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _reviews.SweepAsync(Ct);
        _state.Cards().Count(c => c.Kind == PrReviews.WaitKind).ShouldBe(1);

        // Once the start works, it starts once.
        _workers.Fail = null;
        _clock.Advance(PrReviews.QueueLookEvery + TimeSpan.FromSeconds(1));
        await _reviews.SweepAsync(Ct);
        Row(Widget, 7).State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task AnUntrackedReposPrKeepsTodaysNoteAndStartsNothing()
    {
        _reviews.Models = NodeModels();
        _github.Login = "bob";
        _github.Queue = GhAnswers.MergeQueue("idle", _gadgetHead);
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 0, 1);
        (await Run(Verbs.ReviewPr, "pr/acme/gadget#9", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, "pr/acme/gadget#9", Row("acme/gadget", 9).Reviewer, "approve", "Fine.")).Error.ShouldBeNull();
        await _reviews.SweepAsync(Ct);
        var started = Started();
        var moved = new string('c', 40);
        _github.Prs["acme/gadget#9"] = _github.Prs["acme/gadget#9"] with { Head = moved };
        Green();

        await _reviews.SweepAsync(Ct);

        Row("acme/gadget", 9).QueueNote.ShouldNotBeNull().ShouldContain("newer than the review");
        Started().ShouldBe(started);
        _github.Merged.ShouldBeEmpty();
    }
}
