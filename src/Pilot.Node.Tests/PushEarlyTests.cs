using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Work reaches the PR early and the base is merged once a round (#752): a finish attempt whose check fails still pushes the plane's
/// commits (plain, auto-merge disarmed first, no PR or review), and the base is merged at most once per go-around.
/// </summary>
public sealed class PushEarlyTests : LegCommanderTestsBase
{
    private const string Check = "dotnet test Tianwen.slnx --filter FullyQualifiedName~FooTests";

    private const string FooFails = """
        Failed Pilot.Tests.FooTests.Works [12 ms]
          Error Message:
           boom
        Failed!  - Failed: 1, Passed: 4, Skipped: 0, Total: 5
        """;

    private readonly FakeGit _recorded;
    private readonly LegCommander _mine;

    public PushEarlyTests()
    {
        _recorded = new FakeGit(_git);
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        _mine = new LegCommander(_state, _workers, _checks, _github, _recorded, new Planes(_recorded), _flights, options, _clock);
    }

    /// <summary>git that runs for real, except what talks to a remote or asks about the base, which it answers and remembers.</summary>
    private sealed class FakeGit(IGit real) : IGit
    {
        private readonly IGit _real = real;

        public List<string[]> Calls { get; } = [];

        /// <summary>How many auto-merge disarms had happened when each push ran.</summary>
        public List<int> DisarmedAtPush { get; } = [];

        public Func<int>? Disarmed { get; set; }

        /// <summary>Run while each push is under way.</summary>
        public Action? OnPush { get; set; }

        /// <summary>When set, a push is refused with it, as a remote that holds commits the plane lacks.</summary>
        public string? PushRefused { get; set; }

        /// <summary>The branch lacks its base until a merge of it runs.</summary>
        public bool Behind { get; set; }

        public int Merges => Calls.Count(c => c is ["merge", "--no-edit", ..]);

        public List<string[]> Pushes => [.. Calls.Where(c => c is ["push", ..])];

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            switch (args)
            {
                case ["fetch", ..]:
                    Calls.Add([.. args]);
                    return Task.FromResult(new GitRun(0, "", ""));
                case ["rev-parse", "--verify", "--quiet", var r] when r.StartsWith("refs/remotes/", StringComparison.Ordinal):
                    return Task.FromResult(new GitRun(1, "", ""));
                case ["merge-base", "--is-ancestor", _, "HEAD"]:
                    return Task.FromResult(new GitRun(Behind ? 1 : 0, "", ""));
                case ["merge", "--no-edit", ..]:
                    Calls.Add([.. args]);
                    return Task.FromResult(new GitRun(0, "", ""));
                case ["push", ..]:
                    Calls.Add([.. args]);
                    DisarmedAtPush.Add(Disarmed?.Invoke() ?? 0);
                    OnPush?.Invoke();
                    return Task.FromResult(PushRefused is { } why ? new GitRun(1, "", why) : new GitRun(0, "", ""));
                default:
                    return _real.RunAsync(args, cwd, cancellationToken);
            }
        }
    }

    private async Task<FlightRow> Flying()
    {
        _recorded.Disarmed = () => _github.AutoMergeDisarmed.Count;
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        (await Leg(Verbs.PlanLeg, "flight/tia1", "name=parser", "goal=Parse", "done-when=It parses", $"check={Check}")).Ok.ShouldBeTrue();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        var flight = _state.Flights().Single();
        Directory.CreateDirectory(Path.Combine(flight.Worktree, "src"));
        File.WriteAllText(Path.Combine(flight.Worktree, "src", "Foo.cs"), "class Foo { }\n");
        Git(flight.Worktree, "add", ".");
        Commit(flight.Worktree, "Foo");
        _checks.Next = new CheckRun(1, FooFails);
        return flight;
    }

    private Task<CommandResult> Finish(params string[] args) =>
        _mine.RunAsync(new CommandRequest { Verb = Verbs.FinishLeg, Target = "flight/TIA1/parser", Args = args, Who = "tests" }, Ct);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ADoneWhoseRerunFailsPushesTheBranchAndTheLegStaysFlying()
    {
        await Flying();

        var finish = await Finish("done", "parsed");

        finish.Ok.ShouldBeFalse();
        L("parser").State.ShouldBe(LegState.Flying);
        var push = _recorded.Pushes.ShouldHaveSingleItem();
        push.ShouldBe(["push", "-u", "origin", "flight/tia1"]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APushOfADoneLegsBranchIsSaidToBeUnderWayWhileItRuns()
    {
        // What a card about unpushed commits is held for (#2220): a go-around the review asked for is pushed with its leg done already.
        await Flying();
        _state.UpdateFlight("TIA1", f => f with { PullRequest = 63, Review = new ReviewRow { State = ReviewState.Changes, Reviewer = "du1-tia1-review", StartedAt = _clock.GetUtcNow() } });
        _checks.Next = new CheckRun(0, "");
        var said = new List<string?>();
        _recorded.OnPush = () => said.Add(_mine.PushStillDue("TIA1"));

        (await Finish("done", "parsed")).Error.ShouldBeNull();

        said.ShouldContain("a push of the branch is under way");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFinishOnAFlightOnTheOwnersHoldIsNotPushedEarly()
    {
        // A running worker's finish is let through on the hold (#771); the push is an outward step the hold does not take.
        await Flying();
        (await _mine.RunAsync(new CommandRequest { Verb = Verbs.Ground, Target = "flight/TIA1", Args = ["waiting", "for", "the", "release"], Who = "me" }, Ct)).Error.ShouldBeNull();

        var finish = await Finish("done", "parsed");

        finish.Ok.ShouldBeFalse();
        L("parser").State.ShouldBe(LegState.Flying);
        _recorded.Pushes.ShouldBeEmpty();
        L("parser").Report.ShouldNotBeNull().ShouldContain("not pushed early: TIA1 is on hold");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedFinishPushesToo()
    {
        await Flying();

        await Finish("failed", "ran out of road");

        L("parser").State.ShouldBe(LegState.Failed);
        _recorded.Pushes.ShouldHaveSingleItem().ShouldBe(["push", "-u", "origin", "flight/tia1"]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APushRefusedAsNonFastForwardIsNotedOnTheLegAndNeverForced()
    {
        await Flying();
        _recorded.PushRefused = "! [rejected] flight/TIA1 -> flight/TIA1 (non-fast-forward)";

        var finish = await Finish("done", "parsed");

        finish.Ok.ShouldBeFalse();
        L("parser").State.ShouldBe(LegState.Flying);
        var report = L("parser").Report.ShouldNotBeNull();
        report.ShouldContain("not pushed early");
        report.ShouldContain("non-fast-forward");
        _recorded.Pushes.ShouldHaveSingleItem().ShouldNotContain(a => a.Contains("force", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnArmedPrIsDisarmedBeforeThePushAndNothingOpensAPrOrAReview()
    {
        var flight = await Flying();
        _github.Pr = GhAnswers.PullRequestByBranch(number: 7, head: "abc", url: "https://github.com/x/tianwen/pull/7");
        _github.AutoMergeArmed.Enqueue((7, "abc", "squash"));
        var calls = new List<string>();
        _github.OnCall = call =>
        {
            calls.Add(call);
            return Task.CompletedTask;
        };

        await Finish("done", "parsed");

        _github.AutoMergeDisarmed.ShouldBe([7]);
        _recorded.DisarmedAtPush.ShouldBe([1]);
        calls.ShouldNotContain(nameof(IGitHub.CreateAsync));
        var after = _state.Flights().Single();
        after.PullRequest.ShouldBe(flight.PullRequest);
        after.Review.ShouldBe(flight.Review);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TwoFinishAttemptsInOneGoAroundMergeTheBaseOnceAndTheNextGoAroundMayMergeAgain()
    {
        var flight = await Flying();
        _recorded.Behind = true;
        // The round after a review's changes: the PR is up and the go-around's finish brings the plane up to date.
        _state.PutFlight(flight with
        {
            PullRequest = 7,
            Review = new ReviewRow { State = ReviewState.Changes, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow },
        });

        (await Finish("done", "first try")).Ok.ShouldBeFalse();
        (await Finish("done", "second try")).Ok.ShouldBeFalse();

        _recorded.Merges.ShouldBe(1);

        _state.PutLeg(L("parser") with { GoArounds = 1 });
        (await Finish("done", "next round")).Ok.ShouldBeFalse();
        (await Finish("done", "next round again")).Ok.ShouldBeFalse();

        _recorded.Merges.ShouldBe(2);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ADoneWhoseRerunFailsPushesEvenWhileTheBranchIsBehindItsBase()
    {
        await Flying();
        _recorded.Behind = true;

        (await Finish("done", "parsed")).Ok.ShouldBeFalse();

        L("parser").State.ShouldBe(LegState.Flying);
        _recorded.Pushes.ShouldHaveSingleItem().ShouldBe(["push", "-u", "origin", "flight/tia1"]);
        (L("parser").Report ?? "").ShouldNotContain("not pushed early");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedFinishPushesEvenWhileTheBranchIsBehindItsBase()
    {
        await Flying();
        _recorded.Behind = true;

        await Finish("failed", "ran out of road");

        L("parser").State.ShouldBe(LegState.Failed);
        _recorded.Pushes.ShouldHaveSingleItem().ShouldBe(["push", "-u", "origin", "flight/tia1"]);
        _recorded.Merges.ShouldBe(0, "a failed finish pushes what the plane holds and merges nothing");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASecondAttemptInTheRoundSkipsTheMergeAndStillPushesAndItsPassingFinalPushGoesThroughWhileBehind()
    {
        var flight = await Flying();
        _recorded.Behind = true;
        // The round after a review's changes: the PR is up, so the passing finish pushes and starts a fresh review.
        _state.PutFlight(flight with
        {
            PullRequest = 7,
            Review = new ReviewRow { State = ReviewState.Changes, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow },
        });

        (await Finish("done", "first try")).Ok.ShouldBeFalse();
        (await Finish("done", "second try")).Ok.ShouldBeFalse();

        _recorded.Merges.ShouldBe(1);
        _recorded.Pushes.Count.ShouldBe(2, "the attempt whose merge was skipped pushes its commits all the same");

        // The round's last attempt passes: its push after the leg is recorded done is a brought one, so a base that moved on since
        // the round's one merge does not refuse it.
        _checks.Next = new CheckRun(0, "all green");
        (await Finish("done", "third try")).Ok.ShouldBeTrue();

        L("parser").State.ShouldBe(LegState.Done);
        _recorded.Merges.ShouldBe(1);
        _recorded.Pushes.Count.ShouldBe(3);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedFinishOfAPlaneWithNothingPastItsBasePushesNothing()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        (await Leg(Verbs.PlanLeg, "flight/tia1", "name=parser", "goal=Parse", "done-when=It parses", $"check={Check}")).Ok.ShouldBeTrue();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");

        await Finish("failed", "no ephemeris here");

        L("parser").State.ShouldBe(LegState.Failed);
        _recorded.Pushes.ShouldBeEmpty();
        L("parser").Report.ShouldBe("no ephemeris here");
    }

    [Fact]
    public void TheWorkerBriefSaysToMergeTheBaseOnceBeforeTheLastCheck()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Pilot.Node", "Flights", "Briefs.Worker.cs"));
        text.ShouldContain("Merge the base once in this round, just before the final check");
        text.ShouldContain("The node pushes the branch on each finish attempt");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("no Pilot.slnx under a src folder above the tests");
    }
}
