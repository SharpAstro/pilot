using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #2155 (DOT243): a fix round queued for checks that failed on a head since replaced by a green one is dropped, and the flight
/// goes to its review, after a node restart too. One flight per repo: TIA2's flying leg holds it, so TIA1's round waits.
/// </summary>
public sealed class GreenHeadToReviewTests : ReviewTestsBase
{
    private const string Test = "Pilot.Node.Tests.FleetTests.ARedTest";
    private const string Findings = "## Blocking\n- the parser drops a token";
    private const string Answer = "the design question's answer: keep a tree, not a list";

    private const string Log = $"""
          Failed {Test} [12 ms]
          Error Message:
           Shouldly.ShouldAssertException : nope
        """;

    private async Task<FlightRow> WithAPrAndARepoHeld()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PrHeadAsPushed(flight);
        await NewFlight("2", "other");
        _state.PutLeg(Other() with { State = LegState.Flying, Worker = "du1-tia2-other", StartedAt = DateTimeOffset.UtcNow });
        return flight;
    }

    // No review yet, the reviewer ended: the checks fail on the PR's head, and the round that answers them waits for the repo.
    private async Task<(FlightRow Flight, string Head)> RoundQueuedForARedHead()
    {
        var flight = await WithAPrAndARepoHeld();
        foreach (var session in _state.Sessions().Where(s => s.Name == Reviewer(flight.Code)))
        {
            _state.PutSession(session with { State = SessionState.Ended });
        }
        _state.UpdateFlight(flight.Code, f => f with { Review = null });
        var head = _github.Pr.ShouldNotBeNull().Head;
        Red();
        (await _legs.ChecksFailedAsync(flight.Code, head, Ct)).ShouldBeNull();
        _state.Cards().ShouldContain(c => c.Kind == LegCommander.NodeFixRoundWaitingKind);
        return (flight, head);
    }

    private void Red()
    {
        _github.Checks = ChoiceStatus.Failing;
        _github.FailedRuns[(_github.Pr.ShouldNotBeNull().Number, false)] = new FailedRun(44, "https://github.com/x/pilot/actions/runs/44", ["build"], Log);
    }

    // A push of the plane's branch, seen by GitHub and by the node's look at the PR.
    private string Push(FlightRow flight)
    {
        File.WriteAllText(Path.Combine(flight.Worktree, $"late-{Guid.NewGuid():N}.txt"), "late\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "late work");
        Git(flight.Worktree, "push", "-q", "origin", flight.Branch);
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = head };
        _state.UpdateFlight(flight.Code, f => f with { GitHubHead = head });
        return head;
    }

    private LegRow Parser() => _state.Legs("TIA1").Single(l => l.Name == "parser");

    private LegRow Other() => _state.Legs("TIA2").Single(l => l.Name == "other");

    private void FreeTheRepo() => _state.PutLeg(Other() with { State = LegState.Planned, Worker = null, StartedAt = null });

    private LegCommander Restarted()
    {
        var options = new NodeOptions(Path.Combine(_root, "node2.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        return new LegCommander(_state, _workers, new FakeChecks(), _github, _git, new Planes(_git), _flights, options, _clock)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
            Models = _legs.Models,
        };
    }

    private void TheReviewStartedInsteadOfARound(FlightRow flight, string old, string head)
    {
        Parser().State.ShouldBe(LegState.Done);
        Parser().GoArounds.ShouldBe(0);
        var now = F(flight.Code);
        var review = now.Review.ShouldNotBeNull();
        review.State.ShouldBe(ReviewState.Reviewing);
        review.ReviewedHead.ShouldBe(head);
        now.FailedTests.ShouldBeNull();
        now.Queued.ShouldBeNull();
        _workers.Started.Last().Name.ShouldBe(Reviewer(flight.Code));
        var card = _state.Cards().Single(c => c.Kind == LegCommander.ReplacedHeadKind);
        card.Bin.ShouldBe(CardBin.Handled);
        card.Detail.ShouldNotBeNull().ShouldContain(CommitRefs.Short(old));
        card.Detail.ShouldContain(CommitRefs.Short(head));
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges || c.Kind == CiBudgets.ChecksFailedKind);
    }

    [Fact]
    public async Task ARoundQueuedForARedHeadIsDroppedForTheReviewOfAGreenHead()
    {
        var (flight, old) = await RoundQueuedForARedHead();
        var head = Push(flight);
        _github.Checks = ChoiceStatus.Passing;
        FreeTheRepo();

        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        TheReviewStartedInsteadOfARound(flight, old, head);
        _state.Cards().ShouldContain(c => c.Kind == LegCommander.ReplacedHeadKind);
    }

    [Fact]
    public async Task ARestartedNodeDropsTheRoundToo()
    {
        var (flight, old) = await RoundQueuedForARedHead();
        var head = Push(flight);
        _github.Checks = ChoiceStatus.Passing;
        FreeTheRepo();
        var restarted = Restarted();

        await restarted.AdvanceAllAsync(Ct);
        await Started(restarted, flight.Code);

        TheReviewStartedInsteadOfARound(flight, old, head);
    }

    [Fact]
    public async Task CardsAlreadyRaisedForTheOldHeadAreClosed()
    {
        var (flight, old) = await RoundQueuedForARedHead();
        var restarted = Restarted();
        // The restarted node lost the waiting round, so it raises the card while the head is still the failed one.
        await restarted.AdvanceAllAsync(Ct);
        Open().ShouldContain(c => c.Kind == LegCommander.ReviewChanges);
        _state.RaiseCard(CardBin.Ring, CiBudgets.ChecksFailedKind, Verbs.FlightTarget(flight.Code), "fails its checks", "the old head", []);
        var head = Push(flight);
        _github.Checks = ChoiceStatus.Passing;
        FreeTheRepo();

        await restarted.AdvanceAllAsync(Ct);
        await Started(restarted, flight.Code);

        TheReviewStartedInsteadOfARound(flight, old, head);
    }

    [Fact]
    public async Task ARedNewHeadKeepsTheRoundAndAddsItsFailingLines()
    {
        var (flight, old) = await RoundQueuedForARedHead();
        var head = Push(flight);
        Red();
        (await _legs.ChecksFailedAsync(flight.Code, head, Ct)).ShouldBeNull();
        await _legs.AdvanceAllAsync(Ct);
        Parser().GoArounds.ShouldBe(0);

        FreeTheRepo();
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        Parser().GoArounds.ShouldBe(1);
        var why = Parser().GoAroundReasons.ShouldHaveSingleItem().Why;
        why.ShouldContain(CommitRefs.Short(old));
        why.ShouldContain(CommitRefs.Short(head));
        why.ShouldContain(Test);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("unread")]
    [InlineData("same head")]
    [InlineData("person")]
    [InlineData("design answer")]
    [InlineData("on hold")]
    [InlineData("loop held")]
    public async Task TheRoundIsKept(string why)
    {
        var (flight, _) = await RoundQueuedForARedHead();
        if (why != "same head")
        {
            Push(flight);
        }
        _github.Checks = why switch { "pending" => ChoiceStatus.Pending, "unread" => null, _ => ChoiceStatus.Passing };
        switch (why)
        {
            case "design answer":
                (await _legs.AnsweredDesignAsync(flight.Code, Answer, LegWatch.Who, null, Ct)).ShouldBeNull();
                break;
            case "person":
                (await Run(Verbs.GoAround, Verbs.LegTarget(flight.Code, "parser"), "controller", "my own reason")).Error.ShouldBeNull();
                break;
            case "on hold":
                _state.UpdateFlight(flight.Code, f => f with { OnHold = new FlightOnHold { By = "the owner", Reason = "wait", Since = DateTimeOffset.UtcNow } });
                break;
            case "loop held":
                ReviewRound[] rounds = [.. Enumerable.Range(1, ReviewConvergence.RunawayRounds).Select(n => new ReviewRound { Round = n, Verdict = ReviewState.Changes, Findings = $"finding of round {n}" })];
                _state.UpdateFlight(flight.Code, f => f with { ReviewRounds = rounds });
                break;
        }

        await NothingDropped(flight);

        if (why is "on hold" or "loop held")
        {
            return;
        }
        FreeTheRepo();
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);
        Parser().GoArounds.ShouldBe(1);
        if (why == "design answer")
        {
            Parser().GoAroundReasons.ShouldHaveSingleItem().Why.ShouldContain(Answer);
        }
    }

    [Fact]
    public async Task ARoundThatAlsoCarriesUnfixedFindingsIsKept()
    {
        var flight = await WithAPrAndARepoHeld();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", Findings)).Error.ShouldBeNull();
        Red();
        (await _legs.ChecksFailedAsync(flight.Code, _github.Pr.ShouldNotBeNull().Head, Ct)).ShouldBeNull();
        Push(flight);
        _github.Checks = ChoiceStatus.Passing;
        var report = F(flight.Code).Review.ShouldNotBeNull().Report;

        // This step alone: a reviewer's verdict has a read head, so the whole sweep would also start a review of the unread one.
        await _legs.DropRoundsOfReplacedHeadsAsync(Ct);

        F(flight.Code).Review.ShouldNotBeNull().Report.ShouldBe(report);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.ReplacedHeadKind);
        FreeTheRepo();
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);
        Parser().GoArounds.ShouldBe(1);
        Parser().GoAroundReasons.ShouldHaveSingleItem().Why.ShouldContain("the parser drops a token");
    }

    private async Task NothingDropped(FlightRow flight)
    {
        var report = F(flight.Code).Review.ShouldNotBeNull().Report;
        var started = _workers.Started.Count;

        await _legs.AdvanceAllAsync(Ct);

        var review = F(flight.Code).Review.ShouldNotBeNull();
        review.State.ShouldBe(ReviewState.Changes);
        review.Report.ShouldBe(report);
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.ReplacedHeadKind);
        _workers.Started.Count.ShouldBe(started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFlightWhoseHeadDidNotChangeCostsNoGitHubCall(bool pushedByAnother)
    {
        var (flight, _) = await RoundQueuedForARedHead();
        if (pushedByAnother)
        {
            // The node's own last push is now older than the head that failed, which GitHub's look names.
            var nodes = F(flight.Code).PushedHead;
            var head = Push(flight);
            Red();
            (await _legs.ChecksFailedAsync(flight.Code, head, Ct)).ShouldBeNull();
            F(flight.Code).PushedHead.ShouldBe(nodes);
        }
        var calls = 0;
        _github.OnCall = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };
        _github.Reads.Clear();

        await _legs.DropRoundsOfReplacedHeadsAsync(Ct);

        calls.ShouldBe(0);
        _github.Reads.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightWithAStuckCallOutIsNotWaitedFor()
    {
        var (flight, _) = await RoundQueuedForARedHead();
        var head = Push(flight);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.OnCall = call =>
        {
            if (call != nameof(IGitHub.SetDraftAsync))
            {
                return Task.CompletedTask;
            }
            entered.TrySetResult();
            return answered.Task;
        };
        var stuck = _legs.ChecksFailedAsync(flight.Code, head, Ct);
        await entered.Task.WaitAsync(Ct);
        _clock.Advance(_legs.StuckAfter + TimeSpan.FromMinutes(1));
        _github.Checks = ChoiceStatus.Passing;

        var step = _legs.DropRoundsOfReplacedHeadsAsync(Ct);

        step.IsCompletedSuccessfully.ShouldBeTrue();
        _state.Cards().ShouldNotContain(c => c.Kind == LegCommander.ReplacedHeadKind);
        answered.SetResult();
        await stuck;
    }

    [Theory]
    [InlineData("the PR's checks failed on abc1234: read them", "abc1234")]
    [InlineData("the PR's checks failed (build) on abc1234: read them", null)]
    [InlineData("the review's findings, not yet fixed: x\n\nthe PR's checks failed on abc1234: read them", null)]
    [InlineData(null, null)]
    public void TheFailedHeadIsReadFromTheReportsOpening(string? report, string? head) =>
        LegCommander.FailedHeadOf(report).ShouldBe(head);
}
