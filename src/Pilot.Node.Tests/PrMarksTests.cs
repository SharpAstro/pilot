using System.Collections.Concurrent;
using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What a flight's review leaves on its PR (#222): the pilot/review status on the head the reviewer read, the one pilot:
/// label, and the report as a COMMENT review once per go-around; and that a write GitHub refuses is a card, not a failed review.
/// </summary>
public abstract class PrMarksTestsBase : IDisposable
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The head the reviewer reads: the flight's plane as it stands, which GitHub's own (stale for a moment after a push) is not.</summary>
    private protected string Reviewed => Git(_state.Flights().Single().Worktree, "rev-parse", "HEAD");

    private protected const string Moved = "beef1111beef1111";

    private protected readonly string _root = Path.Combine(Path.GetTempPath(), "p2m-" + Guid.NewGuid().ToString("N")[..8]);
    private protected readonly NodeState _state;
    private protected readonly FakeWorkers _workers = new();
    private protected readonly FakeGitHub _github = new();
    private protected readonly FlightCommander _flights;
    private protected readonly LegCommander _legs;

    /// <summary>The git every commander of the test runs: <see cref="FakeRepoGit"/>, or real git for a class that is about git itself. See <see cref="TestGit"/> (#813).</summary>
    private protected readonly IGit _git;

    private readonly TestGit _testGit;

    /// <param name="journal">Where the node writes; a test that reads the black box gives a file journal.</param>
    /// <param name="realGit">Real git for a class that is about git itself; the in-memory one otherwise (#813).</param>
    protected PrMarksTestsBase(INodeJournal? journal = null, bool realGit = false)
    {
        _state = new NodeState(journal ?? new InMemoryJournal(), TimeProvider.System);
        // Real: a repo with a bare origin, so a flight's push is a real one: the seed, built once a run and copied.
        _git = _testGit = new TestGit(_root, realGit, () => SeedRepo.Make(_root));
        var git = _git;
        _flights = new FlightCommander(_state, new Planes(git), TimeProvider.System, _workers);
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        _legs = new LegCommander(_state, _workers, new FakeChecks(), _github, git, new Planes(git), _flights, options, TimeProvider.System)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
        };
    }

    private protected string Repo => Path.Combine(_root, "tianwen");

    /// <summary>Runs this test on git itself, before it has used the repo: for a test of a class that otherwise checks what the node decides.</summary>
    private protected void RealGit() => _testGit.UseReal();

    public virtual void Dispose()
    {
        if (_testGit.IsReal)
        {
            try
            {
                Git(Repo, "worktree", "prune");
            }
            catch (InvalidOperationException)
            {
            }
        }
        _testGit.Release();
        TestDirs.DeleteTree(_root);
        _testGit.Verify();
    }

    private protected static string Git(string cwd, params string[] args)
    {
        if (TestGit.Answer(cwd, args) is { } answered)
        {
            return answered;
        }
        return HelperGit.Run(cwd, args);
    }

    private protected Task<CommandResult> Run(string verb, string target, string who, params string[] args) =>
        verb is Verbs.CreateFlight or Verbs.Connect or Verbs.Land
            ? _flights.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who }, Ct)
            : _legs.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who }, Ct);

    private protected FlightRow F(string code) => _state.Flights().Single(f => f.Code == code);

    private protected CardRow[] Open() => _state.Cards(openOnly: true);

    private protected static string Reviewer(string code) => $"du1-{code.ToLowerInvariant()}-review";

    /// <summary>A flight with one leg flown as a worker flies it, its PR opened and its reviewer started.</summary>
    private protected async Task<FlightRow> Opened()
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", "1", "Flight 1")).Ok.ShouldBeTrue();
        await _flights.WhenAdvancedAsync();
        var flight = _state.Flights().Single();
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", "name=parser", "goal=Do it", "done-when=It is done", "item=The step")).Ok.ShouldBeTrue();
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, "parser"), "controller")).Error.ShouldBeNull();
        var worker = _state.Legs(flight.Code).Single().Worker.ShouldNotBeNull();
        File.WriteAllText(Path.Combine(flight.Worktree, "parser.txt"), "work\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "parser work");
        (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, "parser"), worker, "1")).Ok.ShouldBeTrue();
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, "parser"), worker, "done", "did it")).Error.ShouldBeNull();
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        return F(flight.Code);
    }

    private protected Task<CommandResult> Verdict(string code, string verdict, string report) =>
        Run(Verbs.Review, Verbs.FlightTarget(code), Reviewer(code), verdict, Answered(code) + report);

    /// <summary>The fix round the node sent itself after a changes verdict, finished by the leg's worker: <see cref="FixRounds.FinishAsync"/>.</summary>
    private protected Task FixRound(string code) =>
        FixRounds.FinishAsync(_legs, _state, code, ["fix.txt"], Git, Ct);

    /// <summary>The table a re-review opens with, answering every earlier point addressed (pilot #1107); empty before any round.</summary>
    private protected string Answered(string code) =>
        ReviewPoints.Number(F(code).ReviewRounds ?? []) is { Count: > 0 } points
            ? "## Earlier points\n" + string.Join("\n", points.Select(p => $"| {p.Id} | addressed | fix.txt:1 |")) + "\n\n"
            : "";

    private protected static string[] Pilot(ConcurrentDictionary<string, byte>? labels) => [.. (labels?.Keys ?? []).Where(l => l.StartsWith("pilot: ", StringComparison.Ordinal))];
}

/// <summary>Part 1 of PrMarksTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class PrMarksTests1 : PrMarksTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task OpeningAFlightsPrLabelsItWithThisNodesCodeAndAStateLabelChangeLeavesItBe()
    {
        var flight = await Opened();

        _github.IssueLabels[71].Keys.ShouldBe(["pilot node: DU1"]);
        // The state label is the PR's one pilot: label; the node label is another kind and stays through every swap.
        Pilot(_github.Labels[71]).ShouldBe(["pilot: reviewing"]);
        (await Verdict(flight.Code, "pass", "every Done-when holds")).Error.ShouldBeNull();
        Pilot(_github.Labels[71]).ShouldBe(["pilot: passed"]);
        _github.IssueLabels[71].Keys.ShouldBe(["pilot node: DU1"]);
    }

    [Fact]
    public async Task APilotLabelSwapLeavesANodeLabelInPlace()
    {
        _github.SetLabels(5, "pilot node: DU1", "pilot: reviewing", "bug");

        await _github.SetPilotLabelAsync(Repo, 5, "pilot: changes", Ct);

        _github.Labels[5].Keys.OrderBy(l => l, StringComparer.Ordinal).ShouldBe(["bug", "pilot node: DU1", "pilot: changes"]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ANodeLabelGitHubRefusesOnTheNewPrIsACardNotAFailedPr()
    {
        _github.IssueLabelFails = "label refused";

        var flight = await Opened();

        flight.PullRequest.ShouldBe(71);
        _state.Cards(openOnly: false).Single(c => c.Kind == "node-label-refused").Detail.ShouldNotBeNull().ShouldContain("label refused");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewStartsPendingOnTheHeadItReadsAndTheFlightRowKeepsWhatWasSet()
    {
        var flight = await Opened();

        // GitHub still says the head from before the push (the fake's): the status goes on the plane's, which the reviewer reads.
        _github.Pr.ShouldNotBeNull().Head.ShouldNotBe(Reviewed);
        var status = _github.Statuses.ShouldHaveSingleItem();
        (status.Sha, status.State, status.Description, status.Url).ShouldBe((Reviewed, "pending", "reviewing", flight.PullRequestUrl));
        _github.LabelCalls.ShouldBe([(71, "pilot: reviewing")]);
        var review = flight.Review.ShouldNotBeNull();
        (review.ReviewedHead, review.StatusState, review.Label, review.ReviewUrl, review.MarksWhy).ShouldBe((Reviewed, "pending", "pilot: reviewing", null, null));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassIsPostedAsACommentReviewAndSetOnTheHeadTheReviewerReadNotALaterOne()
    {
        var flight = await Opened();
        // The branch moves after the review started: the pass must not attach to code the reviewer never saw.
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = Moved };

        (await Verdict(flight.Code, "pass", "every Done-when holds")).Error.ShouldBeNull();

        var posted = _github.Posted.ShouldHaveSingleItem();
        (posted.Repo, posted.Number).ShouldBe(("x/tianwen", 71));
        using var payload = System.Text.Json.JsonDocument.Parse(posted.Payload);
        payload.RootElement.GetProperty("event").GetString().ShouldBe("COMMENT");
        payload.RootElement.GetProperty("commit_id").GetString().ShouldBe(Reviewed);
        payload.RootElement.GetProperty("body").GetString().ShouldNotBeNull().ShouldContain("every Done-when holds");
        var last = _github.Statuses.Last();
        (last.Sha, last.State, last.Description).ShouldBe((Reviewed, "success", $"passed at {Reviewed[..9]}"));
        last.Url.ShouldBe("https://github.com/x/tianwen/pull/71#pullrequestreview-9001");
        _github.Statuses.ShouldAllBe(s => s.Sha == Reviewed);
        var review = F(flight.Code).Review.ShouldNotBeNull();
        (review.State, review.StatusState, review.Label, review.ReviewUrl, review.MarksWhy)
            .ShouldBe((ReviewState.Passed, "success", "pilot: passed", "https://github.com/x/tianwen/pull/71#pullrequestreview-9001", null));
        Open().ShouldContain(c => c.Kind == LegCommander.PrReady);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChangesSetFailureWithTheFirstFindingAndTheLabelsReplaceEachOther()
    {
        var flight = await Opened();
        // A label of someone else's stays; every pilot: label but the current one goes.
        _github.SetLabels(71, "bug", "pilot: conflicts");

        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workers.Hold = up.Task;
        (await Verdict(flight.Code, "changes", "- the null check in Parse is gone\n- no test for it")).Error.ShouldBeNull();

        _github.Statuses.Last().ShouldBe((Reviewed, "failure", "changes: the null check in Parse is gone", "https://github.com/x/tianwen/pull/71#pullrequestreview-9001"));
        Pilot(_github.Labels[71]).ShouldBe(["pilot: changes"]);
        _github.Labels[71].Keys.ShouldContain("bug");

        // The node's fix round (fixing once its worker is up), then a fresh review and its pass replace it in turn: one pilot: label throughout.
        await FixRounds.StartedAsync(_legs, _github, 71, flight.Code, up, Ct);
        Pilot(_github.Labels[71]).ShouldBe(["pilot: fixing"]);
        await FixRound(flight.Code);
        Pilot(_github.Labels[71]).ShouldBe(["pilot: reviewing"]);
        (await Verdict(flight.Code, "pass", "fixed")).Error.ShouldBeNull();
        Pilot(_github.Labels[71]).ShouldBe(["pilot: passed"]);
        _github.LabelCalls.Select(c => c.Label).ShouldBe(["pilot: reviewing", "pilot: changes", "pilot: fixing", "pilot: reviewing", "pilot: passed"]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARoundSentOnTheFindingsLabelsItChangesThenFixingOnceItsWorkerIsUp()
    {
        var flight = await Opened();
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workers.Hold = up.Task;

        (await Verdict(flight.Code, "changes", "- the null check in Parse is gone")).Error.ShouldBeNull();

        Pilot(_github.Labels[71]).ShouldBe(["pilot: changes"]);
        await FixRounds.StartedAsync(_legs, _github, 71, flight.Code, up, Ct);
        Pilot(_github.Labels[71]).ShouldBe(["pilot: fixing"]);
        F(flight.Code).Review.ShouldNotBeNull().Label.ShouldBe("pilot: fixing");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARoundWhoseWorkerFailsToStartLeavesTheLabelAtChanges()
    {
        var flight = await Opened();
        _workers.Fail = new InvalidOperationException("claude refused the start");

        // The verdict stands; the command says the round's start failed.
        (await Verdict(flight.Code, "changes", "- the null check in Parse is gone")).Error.ShouldBe("claude refused the start");
        await _legs.WhenNotStartingAsync(flight.Code, TimeSpan.FromMinutes(5), Ct);

        _state.Legs(flight.Code).ShouldAllBe(l => l.State == LegState.Done);
        Pilot(_github.Labels[71]).ShouldBe(["pilot: changes"]);
        _github.LabelCalls.Select(c => c.Label).ShouldNotContain("pilot: fixing");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OneCommentReviewIsPostedPerGoAroundAndTheEarlierOnesAreLeftAlone()
    {
        var flight = await Opened();
        (await Verdict(flight.Code, "changes", "first round")).Error.ShouldBeNull();
        // The node sends the fix round itself; the worker's finish starts the second review.
        await FixRound(flight.Code);
        F(flight.Code).Review.ShouldNotBeNull().ReviewUrl.ShouldBeNull();
        _github.Posted.Count.ShouldBe(1);

        (await Verdict(flight.Code, "pass", "second round")).Error.ShouldBeNull();

        _github.Posted.Count.ShouldBe(2);
        _github.Posted.Select(p => System.Text.Json.JsonDocument.Parse(p.Payload).RootElement.GetProperty("event").GetString()).ShouldAllBe(e => e == "COMMENT");
        _github.Posted.ToArray()[0].Payload.ShouldContain("first round");
        _github.Posted.ToArray()[1].Payload.ShouldContain("second round");
        F(flight.Code).Review.ShouldNotBeNull().ReviewUrl.ShouldNotBeNull().ShouldEndWith("pullrequestreview-9002");
    }
}

/// <summary>Part 2 of PrMarksTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class PrMarksTests2 : PrMarksTestsBase
{
    // PIL1898 R1.1: the verdict label is chosen inside the flight's gate, not before waiting for it. Chosen before, a recheck queued behind
    // another write would still write the label it read while the leg was done, and land it over the fixing the round's start had set.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheVerdictLabelIsChosenOnceTheFlightsGateIsHeldNotWhenTheWriteIsAsked()
    {
        var flight = await Opened();
        (await Verdict(flight.Code, "pass", "every Done-when holds")).Error.ShouldBeNull();
        Pilot(_github.Labels[71]).ShouldBe([PilotMarks.Passed]);
        // The row says another label than the verdict's, so the gate's current holder (an apply) writes passed again and is held doing it.
        _state.PutFlight(F(flight.Code) with { Review = F(flight.Code).Review.ShouldNotBeNull() with { Label = PilotMarks.Reviewing } });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.LabelHold = release.Task;
        _github.LabelHoldOn = 1;
        var marks = new PrMarks(_state, _github, new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"));
        var holder = marks.ApplyAsync(flight.Code, Ct);
        await _github.LabelHoldReached.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        // The recheck asks for its label while the leg is still done, then the round's worker is recorded as flying, all before the gate is free.
        var recheck = marks.SetVerdictLabelAsync(flight.Code, flight.RepoPath, 71, Ct);
        recheck.IsCompleted.ShouldBeFalse();
        foreach (var leg in _state.Legs(flight.Code))
        {
            // Started after the verdict, as a round's worker is: a leg flying before a pass does not make the label fixing.
            _state.PutLeg(leg with { State = LegState.Flying, StartedAt = DateTimeOffset.UtcNow.AddMinutes(1) });
        }
        release.SetResult();
        await Task.WhenAll(holder, recheck);

        Pilot(_github.Labels[71]).ShouldBe([PilotMarks.Fixing]);
        _state.Flights().Single().Review.ShouldNotBeNull().Label.ShouldBe(PilotMarks.Fixing);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnlyAConflictingPrIsLabelledConflictsARebaseOnlyOneIsNot()
    {
        var flight = await Opened();
        var open = _github.Pr.ShouldNotBeNull();

        // Mergeable but not rebaseable: GitHub's word is MERGEABLE, the node lays it squashed, so there is nothing to fix and no label.
        await _legs.NoteGitHubAsync(flight.Code, open with { Mergeable = "MERGEABLE", Rebaseable = false }, queued: false, Ct);
        Pilot(_github.Labels[71]).ShouldBe(["pilot: reviewing"]);
        F(flight.Code).Review.ShouldNotBeNull().LabelOverride.ShouldBeNull();

        // A real conflict still sets it.
        await _legs.NoteGitHubAsync(flight.Code, open with { Mergeable = "CONFLICTING", Rebaseable = false }, queued: false, Ct);
        F(flight.Code).Review.ShouldNotBeNull().LabelOverride.ShouldBe(PilotMarks.Conflicts);
        Pilot(_github.Labels[71]).ShouldBe([PilotMarks.Conflicts]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AWriteGitHubRefusesIsACardAndNeverFailsTheReviewOrLosesTheVerdict()
    {
        var flight = await Opened();
        _github.PostFails = new FlightException("GitHub refused the review: Resource not accessible");
        _github.StatusFails = "GitHub refused the status: no permission";
        _github.LabelFails = "GitHub refused the label: rate limited";

        (await Verdict(flight.Code, "pass", "all good")).Error.ShouldBeNull();

        var review = F(flight.Code).Review.ShouldNotBeNull();
        review.State.ShouldBe(ReviewState.Passed);
        review.MarksWhy.ShouldNotBeNull().ShouldContain("no permission");
        review.MarksWhy.ShouldContain("rate limited");
        review.MarksWhy.ShouldContain("Resource not accessible");
        (review.StatusState, review.Label, review.ReviewUrl).ShouldBe(("pending", "pilot: reviewing", null));
        // A line to read (Handled, born closed): the node sets the marks itself at its next look, so nothing is asked of the person.
        var card = _state.Cards().Single(c => c.Kind == PrMarks.RefusedKind);
        card.Bin.ShouldBe(CardBin.Handled);
        card.Title.ShouldStartWith("GitHub refused a mark on TIA1's PR #71: the review comment: GitHub refused the review: Resource not accessible");
        // The merge is still offered: the review passed.
        Open().ShouldContain(c => c.Kind == LegCommander.PrReady);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARefusedWriteIsSetAtTheNextLookWithoutPostingTheReviewTwiceAndTheCardCloses()
    {
        var flight = await Opened();
        _github.StatusFails = "GitHub refused the status: rate limited";
        (await Verdict(flight.Code, "pass", "all good")).Error.ShouldBeNull();
        _github.Posted.Count.ShouldBe(1);
        F(flight.Code).Review.ShouldNotBeNull().MarksWhy.ShouldNotBeNull();
        var cards = _state.Cards().Count(c => c.Kind == PrMarks.RefusedKind);
        cards.ShouldBe(1);

        // Still refused: the same why is not carded again.
        await _legs.RetryMarksAsync(Ct);
        _state.Cards().Count(c => c.Kind == PrMarks.RefusedKind).ShouldBe(cards);

        _github.StatusFails = null;
        await _legs.RetryMarksAsync(Ct);

        var review = F(flight.Code).Review.ShouldNotBeNull();
        (review.StatusState, review.Label, review.MarksWhy).ShouldBe(("success", "pilot: passed", null));
        _github.Statuses.Last().ShouldBe((Reviewed, "success", $"passed at {Reviewed[..9]}", review.ReviewUrl));
        _github.Posted.Count.ShouldBe(1);
        _state.Cards().Count(c => c.Kind == PrMarks.RefusedKind).ShouldBe(cards);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewCommentThatWasRefusedIsPostedAtTheNextLook()
    {
        var flight = await Opened();
        _github.PostFails = new FlightException("GitHub refused the review: nope");
        (await Verdict(flight.Code, "changes", "fix the parser")).Error.ShouldBeNull();
        _github.Posted.ShouldBeEmpty();
        // The status and the label are set without the link; the comment is what is left.
        F(flight.Code).Review.ShouldNotBeNull().MarksWhy.ShouldNotBeNull().ShouldContain("nope");
        _github.Statuses.Last().State.ShouldBe("failure");

        _github.PostFails = null;
        await _legs.RetryMarksAsync(Ct);

        _github.Posted.ShouldHaveSingleItem().Payload.ShouldContain("fix the parser");
        var review = F(flight.Code).Review.ShouldNotBeNull();
        review.MarksWhy.ShouldBeNull();
        // The status already stood at failure, but linked the PR page: it is set again with the comment's link.
        review.ReviewUrl.ShouldNotBeNull();
        _github.Statuses.Last().Url.ShouldBe(review.ReviewUrl);
        _github.Statuses.Last().State.ShouldBe("failure");
    }

    [Fact]
    public void ThePullRequestPageSaysWhichRepoAReviewIsPostedOn()
    {
        PrMarks.RepoOf("https://github.com/SharpAstro/pilot/pull/222").ShouldBe("SharpAstro/pilot");
        PrMarks.RepoOf("https://example.com/").ShouldBeNull();
        PrMarks.RepoOf(null).ShouldBeNull();
    }

}
