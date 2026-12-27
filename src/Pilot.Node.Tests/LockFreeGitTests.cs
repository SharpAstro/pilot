using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The calls to GitHub and git a command makes never hold the leg or flight commander's lock (PIL338): with a gh or a git that
/// takes 30 seconds, a merge, an open-pr, a verdict, a rebase or a landing of one flight leaves every other flight's commands
/// answering at once, a second ask of the same flight is refused (or waits) on that flight alone, and a flight that changed while
/// its call was out is not overwritten by what the call found.
/// </summary>
public sealed class LockFreeGitTests : ReviewTestsBase
{
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(1);

    /// <summary>How long a test lets a command that should wait show that it did not answer: a refusal would have come back in far less.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest a held call is held when a test never lets it go, as a gh that hangs.</summary>
    private static readonly TimeSpan Hung = TimeSpan.FromSeconds(30);

    /// <summary>A call held until the test lets it go, and told when it has been reached.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public async Task PassAsync()
        {
            _reached.TrySetResult();
            await Task.WhenAny(_open.Task, Task.Delay(Hung));
        }

        public void Open() => _open.TrySetResult();
    }

    /// <summary>git that holds the calls <paramref name="holds"/> says to, as a push that takes half a minute.</summary>
    private sealed class GatedGit(IGit inner, Gate gate, Func<IReadOnlyList<string>, bool> holds) : IGit
    {
        public async Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            if (holds(args))
            {
                await gate.PassAsync();
            }
            return await inner.RunAsync(args, cwd, cancellationToken);
        }
    }

    private async Task<(CommandResult Result, TimeSpan Took)> Timed(Func<Task<CommandResult>> run)
    {
        var clock = Stopwatch.StartNew();
        var result = await run();
        return (result, clock.Elapsed);
    }

    private async Task Within(Task task, string what)
    {
        (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(120), Ct))).ShouldBe(task, what); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        await task;
    }

    // A flight with a leg planned, for another flight's commands to run on while the first one's call is out.
    private async Task<string> OtherFlight()
    {
        var other = await NewFlight("2", "moons");
        return other.Code;
    }

    private async Task AnOtherFlightsCommandsAnswerAtOnce(string other, Task held)
    {
        var (plan, planTook) = await Timed(() => Run(Verbs.PlanLeg, Verbs.FlightTarget(other), "controller", "name=sun", "goal=Draw the sun", "done-when=It shows", "item=Draw it"));
        (plan.Ok, planTook < Quick).ShouldBe((true, true), plan.Error);
        var (check, checkTook) = await Timed(() => Run(Verbs.Check, Verbs.LegTarget(other, "moons"), "controller", "1"));
        (check.Ok, checkTook < Quick).ShouldBe((true, true), check.Error);
        // Another flight's start goes through meanwhile too, as the plane it makes is its own.
        var start = await Run(Verbs.StartLeg, Verbs.LegTarget(other, "moons"), "controller");
        start.Ok.ShouldBeTrue(start.Error);
        held.IsCompleted.ShouldBeFalse("the held call is still out: nothing waited for it");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeHeldInGitHubLeavesAnotherFlightsCommandsAnsweringAtOnceAndASecondMergeOfItsFlightIsRefused()
    {
        var (flight, _) = await Passed("1");
        var other = await OtherFlight();
        var gate = new Gate();
        _github.OnCall = call => call == nameof(IGitHub.MergeAsync) ? gate.PassAsync() : Task.CompletedTask;
        var head = _github.PrOrThrow.Head;

        var merge = Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", head);
        await Within(gate.Reached, "the merge reached GitHub");

        await AnOtherFlightsCommandsAnswerAtOnce(other, merge);
        var again = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", head);
        // A repeat of a merge that is running is coalesced (PIL575): ok, not refused (CoalesceGuardTests covers the stuck one).
        again.Ok.ShouldBeTrue(again.Error);
        again.Made.ShouldNotBeNull().ShouldContain(LegCommander.AlreadyInProgress);

        gate.Open();
        var done = await merge;
        done.Ok.ShouldBeTrue(done.Error);
        F(flight.Code).State.ShouldBe(FlightState.Landed);
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnOpenPrHeldInGitHubLeavesAnotherFlightsCommandsAnsweringAtOnceAndRecordsThePrAfter()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var other = await OtherFlight();
        var gate = new Gate();
        _github.OnCall = call => call == nameof(IGitHub.CreateAsync) ? gate.PassAsync() : Task.CompletedTask;

        var open = Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        await Within(gate.Reached, "the PR was being made");

        await AnOtherFlightsCommandsAnswerAtOnce(other, open);
        F(flight.Code).PullRequest.ShouldBeNull();

        gate.Open();
        var done = await open;
        done.Ok.ShouldBeTrue(done.Error);
        F(flight.Code).PullRequest.ShouldBe(_github.PrOrThrow.Number);
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnOpenPrHeldInAPushLeavesAnotherFlightsCommandsAnsweringAtOnce()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var other = await OtherFlight();
        var gate = new Gate();
        var git = new GatedGit(_git, gate, args => args is ["push", ..]);
        var legs = Another(git);

        var open = legs.RunAsync(new CommandRequest { Verb = Verbs.OpenPr, Target = Verbs.FlightTarget(flight.Code), Who = "controller" }, Ct);
        await Within(gate.Reached, "the push was out");

        var (plan, planTook) = await Timed(() => legs.RunAsync(new CommandRequest { Verb = Verbs.PlanLeg, Target = Verbs.FlightTarget(other), Args = ["name=sun", "goal=Draw the sun", "done-when=It shows", "item=Draw it"], Who = "controller" }, Ct));
        (plan.Ok, planTook < Quick).ShouldBe((true, true), plan.Error);
        open.IsCompleted.ShouldBeFalse();

        gate.Open();
        (await open).Ok.ShouldBeTrue();
        await Started(legs, flight.Code);
        F(flight.Code).PullRequest.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnUpdateHeldInAFetchLeavesAnotherFlightsCommandsAnsweringAtOnce()
    {
        var (flight, _) = await Passed("1");
        var other = await OtherFlight();
        var gate = new Gate();
        var git = new GatedGit(_git, gate, args => args is ["fetch", ..]);
        var legs = Another(git);

        var rebase = legs.BringUpToDateAsync(flight.Code, Ct);
        await Within(gate.Reached, "the fetch was out");

        var (plan, planTook) = await Timed(() => legs.RunAsync(new CommandRequest { Verb = Verbs.PlanLeg, Target = Verbs.FlightTarget(other), Args = ["name=sun", "goal=Draw the sun", "done-when=It shows", "item=Draw it"], Who = "controller" }, Ct));
        (plan.Ok, planTook < Quick).ShouldBe((true, true), plan.Error);
        // A merge of the flight being updated is refused on that flight, not queued behind the node.
        var merge = await legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = Verbs.FlightTarget(flight.Code), Args = [_github.PrOrThrow.Head], Who = "controller" }, Ct);
        merge.Error.ShouldNotBeNull().ShouldContain("is being brought up to date with its base already");
        rebase.IsCompleted.ShouldBeFalse();

        gate.Open();
        (await rebase).ShouldBeNull();
    }

    /// <summary>A head that only merged its base keeps the pass; where the base is, GitHub says, and what the review became meanwhile stands.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Slow")]
    public async Task KeepingAPassHeldInGitHubLeavesAnotherFlightsCommandsAnsweringAtOnceAndKeepsThatPassAlone(bool reviewedAnewMeanwhile)
    {
        var (flight, _) = await Passed("1");
        var other = await OtherFlight();
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");
        Git(flight.Worktree, "fetch", "-q", "origin");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "-q", "--no-edit", flight.Base);
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        var gate = new Gate();
        _github.OnCall = call => call == nameof(IGitHub.BranchTipAsync) ? gate.PassAsync() : Task.CompletedTask;

        var start = Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "controller");
        await Within(gate.Reached, "GitHub was asked where the base is");
        await AnOtherFlightsCommandsAnswerAtOnce(other, start);
        const string another = "0123456789012345678901234567890123456789";
        if (reviewedAnewMeanwhile)
        {
            _state.PutFlight(F(flight.Code) with { Review = F(flight.Code).Review.ShouldNotBeNull() with { ReviewedHead = another } });
        }
        var reviewers = _workers.Started.Count(s => s.Name == Reviewer(flight.Code));
        gate.Open();
        var asked = await start;

        _state.Cards().Any(c => c.Kind == "review-kept").ShouldBe(!reviewedAnewMeanwhile);
        F(flight.Code).Review.ShouldNotBeNull().ShouldSatisfyAllConditions(
            r => r.State.ShouldBe(ReviewState.Passed),
            r => r.ReviewedHead.ShouldBe(reviewedAnewMeanwhile ? another : head));
        asked.Way.ShouldBe(reviewedAnewMeanwhile ? RefusalWays.Moved : null, asked.Error);
        await Started(_legs, flight.Code);
        _workers.Started.Count(s => s.Name == Reviewer(flight.Code)).ShouldBe(reviewers, "and no reviewer is started over it");
    }

    /// <summary>Two starts of one flight's review, the first held while GitHub is asked: the second one's reviewer is the one that reads, and the first is told so.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Slow")]
    public async Task AReviewAskedForAgainWhileTheFirstAskIsHeldInGitHubIsStartedOnce(bool secondIsUpAlready)
    {
        var (flight, _) = await Passed("1");
        File.WriteAllText(Path.Combine(flight.Worktree, "own.txt"), "a commit of the branch's own\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "commit", "-q", "-m", "one more");
        var reviewers = _workers.Started.Count(s => s.Name == Reviewer(flight.Code));
        var gate = new Gate();
        var asks = 0;
        _github.OnCall = call => call == nameof(IGitHub.BranchTipAsync) && Interlocked.Increment(ref asks) == 1 ? gate.PassAsync() : Task.CompletedTask;

        var first = Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "controller");
        await Within(gate.Reached, "GitHub was asked where the base is");
        (await Run(Verbs.StartReview, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        if (secondIsUpAlready)
        {
            await Started(_legs, flight.Code);
        }
        gate.Open();
        var told = await first;
        await Started(_legs, flight.Code);

        told.Error.ShouldBeNull();
        told.Made.ShouldNotBeNull().ShouldContain(LegCommander.AlreadyInProgress);
        _workers.Started.Count(s => s.Name == Reviewer(flight.Code)).ShouldBe(reviewers + 1);
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
    }

    // Pilot #871: an open-pr that met another step's call out for its flight (the sweep's push, a check rerun, a rebase) was refused as busy,
    // and failed a loaded run of MergedUnderLegTests; it waits for the flight to be free, as the node's own rebase does, and then opens.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnOpenPrAskedWhileAnotherStepHasCallsOutForTheFlightWaitsForThemInsteadOfBeingRefusedBusy()
    {
        var (flight, _) = await Passed("1");
        var gate = new Gate();
        var git = new GatedGit(_git, gate, args => args is ["fetch", ..]);
        var legs = Another(git);

        var rebase = legs.BringUpToDateAsync(flight.Code, Ct);
        await Within(gate.Reached, "the fetch of the update was out");

        var open = legs.RunAsync(new CommandRequest { Verb = Verbs.OpenPr, Target = Verbs.FlightTarget(flight.Code), Who = "controller" }, Ct);
        // Not answered while the flight's calls are out: a refusal would come back at once. The pause is only a quick fail for that; the proof
        // that the open waited is the end below (ok, not busy), which holds however long the pause was, so a loaded machine cannot flip it.
        (await Task.WhenAny(open, Task.Delay(Settle, Ct))).ShouldNotBe(open, "the open-pr waited for the flight to be free");

        gate.Open();
        (await rebase).ShouldBeNull();
        var done = await open;

        done.Ok.ShouldBeTrue($"{done.Error} (way: {done.Way ?? "none"})");
        done.Way.ShouldNotBe(RefusalWays.Busy);
    }

    // Pilot #871: the node's own sweep takes its flights one at a time, so it leaves a flight whose calls are out to the next sweep instead of
    // waiting inside open-pr with every flight behind it.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheSweepLeavesAFlightWhoseCallsAreOutToItsNextSweepInsteadOfWaitingInOpenPr()
    {
        // Every leg done and no PR yet, so open-pr is the sweep's next step for it (a Passed flight has its PR already).
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var gate = new Gate();
        var git = new GatedGit(_git, gate, args => args is ["fetch", ..]);
        var legs = Another(git);
        // A test's commander does not advance flights by itself (RoleModels.Advances); the sweep is what is under test here.
        legs.Models = new RoleModels(new NodeSettings());

        var rebase = legs.BringUpToDateAsync(flight.Code, Ct);
        await Within(gate.Reached, "the fetch of the update was out");

        var clock = Stopwatch.StartNew();
        await legs.AdvanceFlightAsync(flight.Code, Ct);
        (clock.Elapsed < Quick).ShouldBeTrue("the sweep answered at once");
        F(flight.Code).PullRequest.ShouldBeNull();

        gate.Open();
        (await rebase).ShouldBeNull();
        await legs.AdvanceFlightAsync(flight.Code, Ct);
        F(flight.Code).PullRequest.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnOpenPrHeldInAPushIsNotRefusedBecauseTheStaleWatchWroteTheFlightsLastMoveMeanwhile()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var gate = new Gate();
        var git = new GatedGit(_git, gate, args => args is ["push", ..]);
        var legs = Another(git);

        var open = legs.RunAsync(new CommandRequest { Verb = Verbs.OpenPr, Target = Verbs.FlightTarget(flight.Code), Who = "controller" }, Ct);
        await Within(gate.Reached, "the push was out");

        // What the stale watch's tick writes from its own reads, with the push out: the open must not take it for a change of the flight (pilot #871).
        var at = DateTimeOffset.UtcNow;
        _state.UpdateFlight(flight.Code, f => f with { LastMovedAt = at, LastMove = "leg parser finished", StaleCause = "idle: a worker", StaleSummary = "idle", StaleSince = at });

        gate.Open();
        var done = await open;

        done.Ok.ShouldBeTrue($"{done.Error} (way: {done.Way ?? "none"})");
        F(flight.Code).PullRequest.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnOpenPrHeldInAPushIsNotRefusedBecauseTheNodeWroteTheQueueNoteMergeQueueAndCiSpendMeanwhile()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        var gate = new Gate();
        var git = new GatedGit(_git, gate, args => args is ["push", ..]);
        var legs = Another(git);

        var open = legs.RunAsync(new CommandRequest { Verb = Verbs.OpenPr, Target = Verbs.FlightTarget(flight.Code), Who = "controller" }, Ct);
        await Within(gate.Reached, "the push was out");

        // Other node-written reads of the flight with the push out (pilot #873): the admission's queue note, the merge queue's position, the CI count.
        _state.UpdateFlight(flight.Code, f => f with { Queued = "waiting for an Opus slot", MergeQueue = "in the merge queue", Ci = new FlightCi { Runs = 1, RunnerMinutes = 2, CountedAt = DateTimeOffset.UtcNow } });

        gate.Open();
        var done = await open;

        done.Ok.ShouldBeTrue($"{done.Error} (way: {done.Way ?? "none"})");
        F(flight.Code).PullRequest.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALandingHeldInGitLeavesAnotherFlightsCommandsAndACreateAnswering()
    {
        var flight = await NewFlight("1", "parser");
        var other = await OtherFlight();
        var gate = new Gate();
        var flights = new FlightCommander(_state, new Planes(new GatedGit(_git, gate, args => args is ["worktree", "remove", ..])), TimeProvider.System, _workers);

        var land = flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget(flight.Code), Who = "controller" }, Ct);
        await Within(gate.Reached, "the plane's removal was out");

        var (connect, connectTook) = await Timed(() => flights.RunAsync(new CommandRequest { Verb = Verbs.Connect, Target = Verbs.FlightTarget(other), Args = [flight.Code], Who = "controller" }, Ct));
        (connect.Ok, connectTook < Quick).ShouldBe((true, true), connect.Error);
        var create = await flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["3", "Sun"], Who = "controller" }, Ct);
        create.Ok.ShouldBeTrue(create.Error);
        land.IsCompleted.ShouldBeFalse();
        // A second landing of the flight is refused, not run over the first.
        var twice = await flights.RunAsync(new CommandRequest { Verb = Verbs.Land, Target = Verbs.FlightTarget(flight.Code), Who = "controller" }, Ct);
        twice.Error.ShouldNotBeNull().ShouldContain("is being landed already");

        gate.Open();
        (await land).Ok.ShouldBeTrue();
        F(flight.Code).State.ShouldBe(FlightState.Landed);
        // The flight that connected to it while it was out flies once it has landed.
        F(other).Connections.ShouldBeEmpty();
        F(other).State.ShouldBe(FlightState.Flying);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightChangedWhileItsMergeWasOutIsNotOverwrittenAndTheMergeIsNotRecorded()
    {
        var (flight, _) = await Passed("1");
        var gate = new Gate();
        _github.AutoMergeAllowed = true;
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 1, 3);
        _github.OnCall = call => call == nameof(IGitHub.PullRequestAsync) ? gate.PassAsync() : Task.CompletedTask;
        var head = _github.PrOrThrow.Head;

        var merge = Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", head);
        await Within(gate.Reached, "the merge asked GitHub for the PR");
        // Another command wrote the flight meanwhile.
        _state.PutFlight(F(flight.Code) with { Title = "Retitled meanwhile" });
        gate.Open();

        var done = await merge;

        done.Ok.ShouldBeFalse();
        done.Error.ShouldNotBeNull().ShouldContain("changed while");
        F(flight.Code).Title.ShouldBe("Retitled meanwhile");
        F(flight.Code).MergeWhenGreen.ShouldBeNull();
        _github.AutoMergeArmed.ShouldBeEmpty();
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeTakenBackHeldInGitHubLeavesAnotherFlightsCommandsAnsweringAtOnceAndASecondPlanLegOfItsFlightIsRefused()
    {
        var (flight, _) = await Passed("1");
        var other = await OtherFlight();
        // A merge armed on the node and on GitHub, which plan-leg takes back.
        _state.PutFlight(F(flight.Code) with { MergeWhenGreen = [_github.PrOrThrow.Head, "squash"] });
        _github.AutoMergeArmed.Enqueue((_github.PrOrThrow.Number, _github.PrOrThrow.Head, "squash"));
        var gate = new Gate();
        _github.OnCall = call => call == nameof(IGitHub.PullRequestAsync) ? gate.PassAsync() : Task.CompletedTask;
        string[] plan = ["name=render", "goal=Draw the planets", "done-when=The capture shows them", "item=Draw them"];

        var first = Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", plan);
        await Within(gate.Reached, "the take-back asked GitHub for the PR");

        await AnOtherFlightsCommandsAnswerAtOnce(other, first);
        var second = await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", plan);
        second.Ok.ShouldBeFalse();
        second.Error.ShouldNotBeNull().ShouldContain("taking its merge back");

        _github.OnCall = null;
        gate.Open();
        var done = await first;

        done.Ok.ShouldBeTrue(done.Error);
        F(flight.Code).MergeWhenGreen.ShouldBeNull();
        _github.AutoMergeDisarmed.ShouldContain(_github.PrOrThrow.Number);
        _state.Cards().ShouldContain(c => c.Kind == LegCommander.MergeTakenBackKind && c.Subject == Verbs.FlightTarget(flight.Code));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AVerdictWhoseFlightChangedWhileItsPrWasBeingMarkedDraftIsNotKept()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Ok.ShouldBeTrue();
        var gate = new Gate();
        _github.OnCall = call => call == nameof(IGitHub.SetDraftAsync) ? gate.PassAsync() : Task.CompletedTask;

        var verdict = Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "the parser drops a row");
        await Within(gate.Reached, "the PR was being marked draft");
        _state.PutFlight(F(flight.Code) with { Title = "Retitled meanwhile" });
        gate.Open();

        var done = await verdict;

        done.Ok.ShouldBeFalse();
        done.Error.ShouldNotBeNull().ShouldContain("changed while");
        F(flight.Code).Title.ShouldBe("Retitled meanwhile");
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightWhoseMarksWereSetMeanwhileIsStillAsItWasForTheMergeThatWasOut()
    {
        // What the node writes about a PR by itself (its labels, its status) comes and goes under a command: not a change of the flight.
        var (flight, _) = await Passed("1");
        var gate = new Gate();
        _github.OnCall = call => call == nameof(IGitHub.MergeAsync) ? gate.PassAsync() : Task.CompletedTask;

        var merge = Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.PrOrThrow.Head);
        await Within(gate.Reached, "the merge reached GitHub");
        await _legs.NoteGitHubAsync(flight.Code, _github.PrOrThrow with { Mergeable = "CONFLICTING" }, queued: false, Ct);
        gate.Open();

        (await merge).Ok.ShouldBeTrue();
    }

    // A second leg commander over the same state, whose git is the given one: how a test holds the node's own git calls.
    private LegCommander Another(IGit git)
    {
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        return new LegCommander(_state, _workers, new FakeChecks(), _github, git, new Planes(git), _flights, options, TimeProvider.System)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
        };
    }
}
