using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A leg planned or started after GitHub merged the flight's PR is not lost (pilot #342): the node rings at once, the leg's work
/// goes to a new PR from the merged base, and landing never removes a plane holding legs not done, commits past the merged head
/// or changes not committed. Git is the in-memory <see cref="FakeRepoGit"/> (a repo, a bare origin and a plane), as the overlap classes run
/// it, and GitHub is the fake; PILOT_TEST_REAL_GIT=1 (CI's Linux Slow job) runs every test here on git itself. See <see cref="TestGit"/>.
/// </summary>
[Trait("Category", "Slow")]
public sealed class MergedUnderLegTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string PrUrl = "https://github.com/x/tianwen/pull/63";
    private const string Subject = "flight/TIA1";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2m-" + Guid.NewGuid().ToString("N")[..8]);
    private string _mergedHead = "";
    private readonly TestGit _testGit;

    public MergedUnderLegTests()
    {
        _testGit = new TestGit(_root, realGit: false, MakeRealRepo, withOrigin: true, withSolution: false);
    }

    private string Repo => Path.Combine(_root, "tianwen");

    private string Plane => Path.Combine(_root, "plane-TIA1");

    private string Origin => Path.Combine(_root, "origin.git");

    public void Dispose()
    {
        try
        {
            if (_testGit.IsReal)
            {
                Git(Repo, "worktree", "prune");
            }
            _testGit.Release();
            TestDirs.DeleteTree(_root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // A temp folder a scanner still holds is the OS's to clear.
        }
        _testGit.Verify();
    }

    private static string Git(string cwd, params string[] args)
    {
        if (TestGit.Answer(cwd, args) is { } answered)
        {
            return answered;
        }
        return HelperGit.Run(cwd, args);
    }

    // What the model starts from, made by git itself on real git: the repo with its first commit, the bare origin and the first push.
    private void MakeRealRepo()
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        Git(Repo, "config", "user.email", "t@example.com");
        Git(Repo, "config", "user.name", "t");
        Commit(Repo, "README.md", "first");
        Git(_root, "init", "-q", "--bare", "-b", "main", Origin);
        Git(Repo, "remote", "add", "origin", Origin);
        Git(Repo, "push", "-q", "origin", "main");
    }

    private void Commit(string cwd, string file, string subject)
    {
        File.WriteAllText(Path.Combine(cwd, file), subject + "\n");
        Git(cwd, "add", ".");
        Git(cwd, "commit", "-q", "-m", subject);
    }

    /// <summary>
    /// TIA1 with its one leg done and its PR #63 merged on GitHub (squashed: main holds the work under another commit), the plane
    /// holding the merged commit, and the PR-ready card still open.
    /// </summary>
    private CardRow Merged(NodeHarness node)
    {
        Git(Repo, "worktree", "add", "-q", "-b", "flight/tia1", Plane);
        Commit(Plane, "parser.txt", "the parser");
        Git(Plane, "push", "-q", "-u", "origin", "flight/tia1");
        _mergedHead = Git(Plane, "rev-parse", "HEAD");
        // The squash merge: the same work in main under another commit.
        Commit(Repo, "parser.txt", "the parser");
        Git(Repo, "push", "-q", "origin", "main");
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = Repo, Issue = 1, Branch = "flight/tia1", Worktree = Plane,
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 63, PullRequestUrl = PrUrl,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow },
        });
        node.State.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
        node.GitHub.Pr = GhAnswers.PullRequestByBranch(state: "merged", number: 63, head: _mergedHead, url: PrUrl);
        return node.State.RaiseCard(CardBin.Ring, LegCommander.PrReady, Subject, "TIA1's PR #63 is ready to merge", "Planets: 1 leg done.",
            [new CardChoice { Label = "Merge", Verb = Verbs.Merge, Target = Subject, Args = [_mergedHead] }], link: PrUrl);
    }

    private static async Task<CommandResult> Send(NodeHarness node, string verb, string target, params string[] args) =>
        (await node.Client.SendAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "tests" }, Ct)).Response.ShouldNotBeNull();

    /// <summary>
    /// What <see cref="Send"/> answered, failed with the refusal's error and way in its message: a refusal under load (a flight busy, a git
    /// step slow) is read from the report, never guessed (pilot #871).
    /// </summary>
    private static string Said(CommandResult result) => $"refused: {result.Error} (way: {result.Way ?? "none"})";

    private static async Task Accepted(NodeHarness node, string verb, string target, params string[] args)
    {
        var result = await Send(node, verb, target, args);
        result.Error.ShouldBeNull(Said(result));
    }

    private static Task Look(NodeHarness node) => node.App.Services.GetRequiredService<PrChecks>().LookAsync(Ct);

    private static string[] Plan => ["name=render", "goal=Draw the planets", "done-when=The capture shows them"];

    private static void PlanNext(NodeHarness node) =>
        node.State.PutLeg(new LegRow { Flight = "TIA1", Name = "render", Order = 2, Goal = "Draw", DoneWhen = "It draws", State = LegState.Planned });

    private static void ShouldHaveRung(NodeHarness node, CardRow ready)
    {
        var flight = node.State.Flights().Single();
        flight.State.ShouldBe(FlightState.Flying);
        flight.MergedHead.ShouldBe(flight.MergedHead.ShouldNotBeNull());
        flight.PullRequest.ShouldBeNull();
        node.State.Cards().Single(c => c.Id == ready.Id).State.ShouldBe(CardState.Closed);
        var ring = node.State.Cards(openOnly: true).Single(c => c.Kind == FlightCommander.MergedUnderLegKind);
        ring.Bin.ShouldBe(CardBin.ForYou);
        ring.Detail.ShouldNotBeNull().ShouldContain("new PR");
        node.GitHub.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task PlanLegAfterTheMergeRingsAtOnceAndTheFlightStaysFlying()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        var ready = Merged(node);

        await Accepted(node, Verbs.PlanLeg, Subject, Plan);

        ShouldHaveRung(node, ready);
        node.State.Flights().Single().MergedHead.ShouldBe(_mergedHead);
        node.State.Legs("TIA1").Select(l => l.Name).ShouldBe(["parser", "render"]);
    }

    // Review note 3: a caller's row read with the lock let go (a push's retry after GH006) may name a PR the flight has moved on from;
    // marking it merged then writes nothing, closes no card and raises none, and returns the caller's row.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task MarkingMergedUnderALegSkipsWriteCardsAndClosingWhenTheRowHoldsAnotherPr()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        var ready = Merged(node);
        var seen = node.State.Flights().Single();
        // The flight moved on to PR #71 after the caller read it at #63.
        var moved = seen with { PullRequest = 71, PullRequestUrl = "https://github.com/x/tianwen/pull/71" };
        node.State.PutFlight(moved);
        var cards = node.State.Cards().Length;

        var returned = node.App.Services.GetRequiredService<FlightCommander>().MarkMergedUnderLeg(seen, _mergedHead, "a push was refused");

        returned.ShouldBe(seen);
        var now = node.State.Flights().Single();
        (now.PullRequest, now.MergedPullRequest, now.MergedHead).ShouldBe((71, null, null));
        now.Review.ShouldNotBeNull();
        node.State.Cards().Length.ShouldBe(cards);
        node.State.Cards().Single(c => c.Id == ready.Id).State.ShouldBe(CardState.Open);
        node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == FlightCommander.MergedUnderLegKind);
    }

    // Review note 4: a flight without a PR has none that merged; its null must not match a row holding no PR and write MergedPullRequest = null.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task MarkingMergedUnderALegSkipsAFlightWithoutAPr()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        Merged(node);
        var noPr = node.State.Flights().Single() with { PullRequest = null, PullRequestUrl = null };
        node.State.PutFlight(noPr);
        var cards = node.State.Cards().Length;

        var returned = node.App.Services.GetRequiredService<FlightCommander>().MarkMergedUnderLeg(noPr, _mergedHead, "a push was refused");

        returned.ShouldBe(noPr);
        node.State.Flights().Single().ShouldBe(noPr);
        node.State.Cards().Length.ShouldBe(cards);
        node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == FlightCommander.MergedUnderLegKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task StartLegAfterTheMergeRingsAtOnce()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        var ready = Merged(node);
        PlanNext(node);

        await Accepted(node, Verbs.StartLeg, "flight/TIA1/render");

        ShouldHaveRung(node, ready);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ADoneLegGoesToANewPrWithTheMergedBaseMergedInAndPushedPlain()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        var ready = Merged(node);
        await Accepted(node, Verbs.PlanLeg, Subject, Plan);
        ShouldHaveRung(node, ready);

        // The new leg's work, committed in the plane, and the leg done.
        Commit(Plane, "render.txt", "the render");
        node.State.PutLeg(node.State.Legs("TIA1").Single(l => l.Name == "render") with { State = LegState.Done });
        node.GitHub.Created.Clear();

        await Accepted(node, Verbs.OpenPr, Subject);

        var flight = node.State.Flights().Single();
        node.GitHub.Created.ShouldHaveSingleItem().Base.ShouldBe("main");
        flight.PullRequest.ShouldBe(71);
        flight.MergedHead.ShouldBeNull();
        // The base as it now stands is merged in, never rebased: the new leg's commit and the old head are both still in the history.
        Git(Plane, "merge-base", "--is-ancestor", "main", "HEAD");
        Git(Plane, "merge-base", "--is-ancestor", _mergedHead, "HEAD");
        // (the old commit and the squash can share an id when made in the same second, so the log is no fixed count: the diff is what counts)
        Git(Plane, "diff", "--name-only", "main", "HEAD").ShouldBe("render.txt");
        Git(Origin, "rev-parse", "flight/tia1").ShouldBe(Git(Plane, "rev-parse", "HEAD"));
        node.State.Cards(openOnly: true).Any(c => c.Kind == FlightCommander.MergedUnderLegKind).ShouldBeFalse();
        node.State.Cards().Any(c => c.Kind == LegCommander.MergeTakenBackKind).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OpenPrRepeatedAfterAPushThatFailedPastTheBaseMergeMergesTheBaseOnce()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        var ready = Merged(node);
        await Accepted(node, Verbs.PlanLeg, Subject, Plan);
        ShouldHaveRung(node, ready);
        Commit(Plane, "render.txt", "the render");
        node.State.PutLeg(node.State.Legs("TIA1").Single(l => l.Name == "render") with { State = LegState.Done });
        node.GitHub.Created.Clear();
        // Main moves on past the squash, so the base's merge into the plane is a real merge commit whatever the commit ids are.
        Commit(Repo, "later.txt", "later work on main");
        Git(Repo, "push", "-q", "origin", "main");

        // The first open-pr merges the base into the plane, then its push is refused by the remote.
        // Both sides refuse with the same stderr line, as GitHub does: a bare exit 1 on real git would reach the node as a refusal
        // with no GH006 text, a different path from the model's (R1.1).
        const string Refusal = "error: GH006: Protected branch update failed for refs/heads/flight/tia1.";
        var hook = Path.Combine(Origin, "hooks", "pre-receive");
        if (_testGit.Fake is { } model)
        {
            model.PreReceive = _ => [Refusal];
        }
        else
        {
            TestDirs.WriteHook(hook, $"#!/bin/sh\necho '{Refusal}' >&2\nexit 1\n");
        }
        var refused = await Send(node, Verbs.OpenPr, Subject);
        refused.Error.ShouldNotBeNull(Said(refused));
        node.State.Flights().Single().MergedHead.ShouldBe(_mergedHead);
        node.GitHub.Created.ShouldBeEmpty();
        var mergedOnce = Git(Plane, "rev-parse", "HEAD");
        Git(Plane, "merge-base", "--is-ancestor", "main", "HEAD");

        if (_testGit.Fake is { } open)
        {
            open.PreReceive = null;
        }
        else
        {
            File.Delete(hook);
        }
        await Accepted(node, Verbs.OpenPr, Subject);

        var flight = node.State.Flights().Single();
        node.GitHub.Created.ShouldHaveSingleItem().Base.ShouldBe("main");
        flight.PullRequest.ShouldBe(71);
        flight.MergedHead.ShouldBeNull();
        // The repeat made no second merge: the head is the one the first try left, and the history past the merged head holds one merge.
        Git(Plane, "rev-parse", "HEAD").ShouldBe(mergedOnce);
        Git(Plane, "rev-list", "--merges", "--count", $"{_mergedHead}..HEAD").ShouldBe("1");
        Git(Origin, "rev-parse", "flight/tia1").ShouldBe(mergedOnce);
        node.State.Cards(openOnly: true).Any(c => c.Kind == FlightCommander.MergedUnderLegKind).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeSeenWhileALegIsPlannedLandsNothingAndRings()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        var ready = Merged(node);
        PlanNext(node);

        await Look(node);

        ShouldHaveRung(node, ready);
        Directory.Exists(Plane).ShouldBeTrue();
        node.State.Cards().Any(c => c.Kind == "landed").ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeSeenWhileALegFliesLandsNothingAndRings()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        var ready = Merged(node);
        node.State.PutLeg(new LegRow { Flight = "TIA1", Name = "render", Order = 2, Goal = "Draw", DoneWhen = "It draws", State = LegState.Flying });

        await Look(node);

        ShouldHaveRung(node, ready);
        Directory.Exists(Plane).ShouldBeTrue();
        node.State.Flights().Single().State.ShouldBe(FlightState.Flying);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeSeenWithUncommittedChangesKeepsThePlaneAndRings()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        Merged(node);
        File.WriteAllText(Path.Combine(Plane, "half.txt"), "not done\n");

        await Look(node);

        node.State.Flights().Single().State.ShouldBe(FlightState.Flying);
        File.Exists(Path.Combine(Plane, "half.txt")).ShouldBeTrue();
        node.State.Cards(openOnly: true).Single(c => c.Kind == "not-landed").Bin.ShouldBe(CardBin.Ring);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALandingRefusedAfterTheMergeSaysTheRealReasonAndOffersLandIt()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        Merged(node);
        File.WriteAllText(Path.Combine(Plane, "half.txt"), "not done\n");

        await Look(node);

        var ring = node.State.Cards(openOnly: true).Single(c => c.Kind == "not-landed");
        var summary = ring.Summary.ShouldNotBeNull();
        // The refusal's own reason, not a pointer to a title; and no word of dropping what is in the plane.
        summary.ShouldContain("half.txt");
        summary.ShouldContain("not committed");
        summary.ShouldNotContain("the title says why");
        summary.ShouldNotContain("by hand");
        summary.Length.ShouldBeLessThanOrEqualTo(240);
        summary.ShouldNotContain(Plane);
        ring.Detail.ShouldNotBeNull().ShouldNotContain("drop");
        var land = ring.Choices.ShouldHaveSingleItem();
        land.Label.ShouldBe("Land it");
        land.Verb.ShouldBe(Verbs.Land);
        land.Target.ShouldBe(Subject);
        // The button's own label is not repeated (the refusal's lower-case "then land it" is its own words).
        summary.ShouldNotContain(land.Label, Case.Sensitive);

        // Once what stood in the way is dealt with, Land it lands the flight and the ring closes with it.
        File.Delete(Path.Combine(Plane, "half.txt"));
        var landed = await Send(node, land.Verb, land.Target, land.Args);
        landed.Ok.ShouldBeTrue(Said(landed));

        node.State.Flights().Single().State.ShouldBe(FlightState.Landed);
        node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == "not-landed");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeFailedCardOfAFlightThatLandedCloses()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        var ready = Merged(node);
        // Landed where the node does not look at it (on the node it moved to): the PR-ready card of the flight is still open here.
        node.State.PutFlight(node.State.Flights().Single() with { State = FlightState.Landed, LandedAt = DateTimeOffset.UtcNow, PullRequest = null });
        node.State.UpdateCard(ready.Id, ready.Title, ready.Detail, ready.Choices, ready.Link, LegCommander.MergeFailed);

        await Look(node);

        node.State.Cards(openOnly: true).ShouldNotContain(c => c.Id == ready.Id);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergedFlightPutAfterStartStaysFlyingPastTheLoopsIntervalUntilATestLooks()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        Merged(node);

        // The loop keeps the live 30 s interval, on a clock only the test moves: nothing looks until it does.
        // Its first look is over once it is waiting on that clock (an Advance before that would be lost).
        await Eventually.Holds(() => node.PrPacing.Waiting > 0, Ct);
        node.State.Flights().Single().State.ShouldBe(FlightState.Flying);
        Directory.Exists(Plane).ShouldBeTrue();

        node.PrPacing.Advance(TimeSpan.FromSeconds(29));
        node.State.Flights().Single().State.ShouldBe(FlightState.Flying);
        // Still waiting out its interval, not gone past it with nothing seen (#762): the loop has not looked yet.
        node.PrPacing.Waiting.ShouldBe(1);

        node.PrPacing.Advance(TimeSpan.FromSeconds(1));
        await Eventually.Holds(() => node.State.Flights().Single().State == FlightState.Landed, Ct);
        node.State.Flights().Single().State.ShouldBe(FlightState.Landed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeSeenWithCommitsPastTheMergedHeadKeepsThePlaneAndRings()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        Merged(node);
        Commit(Plane, "late.txt", "a late commit");

        await Look(node);

        node.State.Flights().Single().State.ShouldBe(FlightState.Flying);
        File.Exists(Path.Combine(Plane, "late.txt")).ShouldBeTrue();
        var ring = node.State.Cards(openOnly: true).Single(c => c.Kind == "not-landed");
        ring.Bin.ShouldBe(CardBin.Ring);
        ring.Detail.ShouldNotBeNull().ShouldContain("a late commit");
    }

    /// <summary>
    /// PIL819: the plane took main after the merge (a commit of another flight, and the merge of main) and holds one review-notes commit
    /// that missed the merge. The ring names that one commit only, and offers a PR with it, not Land it, which would be refused again.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnlyTheFlightsOwnCommitThatMissedTheMergeIsNamedAndTheChoiceIsAPrWithIt()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        Merged(node);
        Commit(Repo, "other.txt", "PIL804: another flight's work");
        Git(Repo, "push", "-q", "origin", "main");
        Commit(Plane, "notes.txt", "PIL819: review notes");
        Git(Plane, "fetch", "-q", "origin");
        Git(Plane, "merge", "-q", "--no-edit", "origin/main");

        await Look(node);

        node.State.Flights().Single().State.ShouldBe(FlightState.Flying);
        var ring = node.State.Cards(openOnly: true).Single(c => c.Kind == "not-landed");
        ring.Title.ShouldBe("1 commit of TIA1 missed the merge of PR #63");
        ring.Detail.ShouldNotBeNull().ShouldContain("PIL819: review notes");
        ring.Detail.ShouldNotContain("another flight's work");
        ring.Detail.ShouldNotContain("Merge ");
        ring.Summary.ShouldNotBeNull().ShouldContain("PIL819: review notes");
        var choice = ring.Choices.ShouldHaveSingleItem();
        choice.Verb.ShouldBe(Verbs.OpenPr);
        choice.Label.ShouldBe("Open a PR for it");
    }

    /// <summary>A plane that only took main after the merge (another flight's commit and the merge of main) holds nothing of its own: it lands.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneThatOnlyTookMainAfterTheMergeLands()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        Merged(node);
        Commit(Repo, "other.txt", "PIL804: another flight's work");
        Git(Repo, "push", "-q", "origin", "main");
        Git(Plane, "fetch", "-q", "origin");
        Git(Plane, "merge", "-q", "--no-edit", "origin/main");

        await Look(node);

        node.State.Flights().Single().State.ShouldBe(FlightState.Landed);
        node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == "not-landed");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheNodesOwnFirstLookIsOverBeforeStartReturnsSoItNeverLandsAStateTheTestPutsAfter()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);

        // The background loop looks once at start; the harness waited for that look, so none is left to come.
        node.App.Services.GetRequiredService<PrChecks>().FirstLook.IsCompletedSuccessfully.ShouldBeTrue();

        // A merged PR with every leg done, put in after start: flying until the test's own look lands it.
        Merged(node);
        node.State.Flights().Single().State.ShouldBe(FlightState.Flying);
        Directory.Exists(Plane).ShouldBeTrue();

        await Look(node);

        node.State.Flights().Single().State.ShouldBe(FlightState.Landed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeSeenWithNothingLeftStillLandsTheFlight()
    {
        await using var node = await NodeHarness.StartAsync(Ct, git: _testGit);
        Merged(node);

        await Look(node);

        node.State.Flights().Single().State.ShouldBe(FlightState.Landed);
        Directory.Exists(Plane).ShouldBeFalse();
    }
}
