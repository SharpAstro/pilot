using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The clock of <see cref="PrFixTestsBase"/>: the wall clock until frozen, then one the test moves. Only the time it reads is fake; timers are the
/// base class's real ones, so a delay the node takes (a verdict's grace of a millisecond) still ends.
/// </summary>
internal sealed class PrFixClock : TimeProvider
{
    private DateTimeOffset? _frozen;

    public override DateTimeOffset GetUtcNow() => _frozen ?? DateTimeOffset.UtcNow;

    /// <summary>Stops the clock at the wall clock's now; from here it moves only by <see cref="Advance"/>.</summary>
    public void Freeze() => _frozen ??= DateTimeOffset.UtcNow;

    public void Advance(TimeSpan span) => _frozen = (_frozen ?? DateTimeOffset.UtcNow) + span;
}

/// <summary>
/// A changes verdict from pilot's review of a PR no flight owns starts a fixer on the PR's branch (#290): on the controller's
/// own PR in a repo the node tracks, by itself; on anyone else's, from a For-you card's Fix it; never for a design question,
/// an untracked repo, or a PR a flight owns. GitHub is a fake gh over bare repos; git is the in-memory <see cref="FakeRepoGit"/> (see
/// <see cref="TestGit"/>), or real git for a class that passes <c>realGit: true</c>, a test that calls <c>RealGit()</c>, or a run with <c>PILOT_TEST_REAL_GIT=1</c>.
/// </summary>
public abstract class PrFixTestsBase : IDisposable
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected readonly string _root = Path.Combine(Path.GetTempPath(), "p2f-" + Guid.NewGuid().ToString("N")[..8]);
    private protected readonly InMemoryJournal _journal = new();

    /// <summary>
    /// The node's clock in these tests: it follows the wall clock until a test calls <see cref="PrFixClock.Freeze"/>, and from then on moves only by
    /// <see cref="PrFixClock.Advance"/>. Timers stay real (a verdict's millisecond grace still fires), so freezing it never makes a test wait.
    /// </summary>
    private protected readonly PrFixClock _clock = new();

    private protected readonly NodeState _state;
    private protected readonly FakeWorkers _workers = new();
    private protected readonly FakeGitHub _github = new();
    private protected readonly PrReviews _reviews;
    private protected readonly NodeOptions _options;

    /// <summary>The git the node under test runs: the model, or <see cref="GitCli"/> on a real-git run.</summary>
    private protected readonly IGit _git;

    private protected readonly TestGit _testGit;

    /// <summary>acme/widget has a clone under the repo roots and a branch on its origin; acme/gadget has no clone.</summary>
    // The two origins, widget's branch and its clone, built once a run and copied into each test's folder, as PrReviewTests'
    // are: about twenty git processes a test otherwise, and the class took 115 s on CI's Windows runner (2026-10-27).
    private protected static readonly Lazy<(string Root, string WidgetHead, string GadgetHead)> Seed = new(() =>
    {
        var root = SeedRepo.NewTemplateRoot();
        var (widget, widgetHead) = PrOrigins.Make(root, "widget", 7);
        var (_, gadgetHead) = PrOrigins.Make(root, "gadget", 9);
        PrOrigins.Git(Path.Combine(root, "work-widget"), "push", "-q", "origin", "HEAD:refs/heads/feature/seven");
        var roots = Path.Combine(root, "repos");
        Directory.CreateDirectory(roots);
        PrOrigins.Git(roots, "clone", "-q", widget, "widget");
        var clone = Path.Combine(roots, "widget");
        PrOrigins.Git(clone, "config", "remote.origin.url", "https://github.com/acme/widget.git");
        PrOrigins.Git(clone, "config", $"url.{widget.Replace('\\', '/')}.insteadOf", "https://github.com/acme/widget.git");
        return (root, widgetHead, gadgetHead);
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <param name="realGit">The class is about git itself, or needs a git behaviour the model lacks: it runs on real git (say which in a comment at the class).</param>
    protected PrFixTestsBase(bool realGit = false)
    {
        _state = new NodeState(_journal, _clock);
        // The model builds the fixture in memory; on real git the seed is built once a run and copied in.
        FakePrOrigins.Shape? shape = null;
        _git = _testGit = new TestGit(_root, realGit, () => SeedRepo.CopyTree(Seed.Value.Root, _root), makeFake: () => (shape = FakePrOrigins.Build(_root)).Git);
        var (widgetHead, gadgetHead) = shape is { } built ? (built.WidgetHead, built.GadgetHead) : (Seed.Value.WidgetHead, Seed.Value.GadgetHead);
        var gadget = Path.Combine(_root, "github", "gadget.git");
        _github.Origins["acme/gadget"] = gadget;
        _github.Login = "ada";
        _github.Prs["acme/widget#7"] = Pr("acme/widget", 7, widgetHead, "ada") with { HeadRef = "feature/seven" };
        _github.Prs["acme/gadget#9"] = Pr("acme/gadget", 9, gadgetHead, "ada") with { HeadRef = "feature/nine" };

        var git = _git;
        _options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1", RepoRootsGiven: [Roots]);
        _reviews = new PrReviews(_state, _workers, _github, git, new Planes(git), new RepoCatalog(_state, _options), _options, _clock)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
            ThreadReadEvery = ThreadEvery,
        };
    }

    /// <summary>How often the node under test reads a working fixer's review threads: every look, unless a class says otherwise (pilot #1970).</summary>
    private protected virtual TimeSpan ThreadEvery => TimeSpan.Zero;

    private protected string Roots => Path.Combine(_root, "repos");

    private protected string WidgetClone => Path.Combine(Roots, "widget");

    private protected static PullRequest Pr(string repo, int number, string head, string author) =>
        GhAnswers.PullRequestByNumber(number: number, head: head, url: $"https://github.com/{repo}/pull/{number}", title: $"PR {number} of {repo}", author: author, baseBranch: "main");

    /// <summary>
    /// Runs this test on git itself, for a test that checks what git does in a class that otherwise checks what the node decides. Called first,
    /// before the test has used the repos: the model's folders are replaced by the real seed, and the PR heads are the seed's.
    /// </summary>
    private protected void RealGit()
    {
        _testGit.UseReal();
        var (widgetHead, gadgetHead) = (Seed.Value.WidgetHead, Seed.Value.GadgetHead);
        _github.Prs["acme/widget#7"] = Pr("acme/widget", 7, widgetHead, "ada") with { HeadRef = "feature/seven" };
        _github.Prs["acme/gadget#9"] = Pr("acme/gadget", 9, gadgetHead, "ada") with { HeadRef = "feature/nine" };
    }

    public void Dispose()
    {
        if (_testGit.IsReal)
        {
            try
            {
                PrOrigins.Git(WidgetClone, "worktree", "prune");
            }
            catch (InvalidOperationException)
            {
            }
        }
        _testGit.Release();
        PrOrigins.Delete(_root);
        // A command the model could not answer may have been swallowed by the node's own catch: the test still fails.
        _testGit.Verify();
    }

    private protected async Task<CommandResult> Run(string verb, string pr, string who, params string[] args)
    {
        var result = await _reviews.RunAsync(new CommandRequest { Verb = verb, Target = $"pr/{pr}", Args = args, Who = who }, Ct);
        // A verdict's delayed sweep (a grace of a millisecond here) may start the node's own fixer: it is waited for now, so it never runs in the middle of
        // the test's next step (the merge queue's Windows run of #1257 saw a press race it).
        if (verb == Verbs.PrVerdict)
        {
            await _reviews.GraceDone.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        return result;
    }

    /// <summary>The table a re-review opens with, each earlier point of the row answered addressed; empty on a first review.</summary>
    private protected static string AnswersOf(PrReviewRow row) =>
        ReviewPoints.ToAnswer(row.Rounds ?? [], row.DesignReads == 2) is { Count: > 0 } earlier
            ? "## Earlier points\n| Point | Answer | Where or reason |\n|---|---|---|\n" + string.Join("\n", earlier.Select(p => $"| {p.Id} | addressed | README.md:1 |")) + "\n\n"
            : "";

    /// <summary>
    /// Reviews <paramref name="pr"/> and gives <paramref name="verdict"/> with these findings; the reviewer's own words. A design question with no single
    /// reaching option is held for a second read before it rings (pilot #1855), so this gives that read too, with the same findings: a test about what
    /// rings after the question stays open is written as it was. A test about the first read alone calls <see cref="FirstRead"/>.
    /// </summary>
    private protected async Task<PrReviewRow> Review(string pr, string verdict, params string[] findings)
    {
        var first = await FirstRead(pr, verdict, findings);
        return first.DesignReads == 1 ? await SecondRead(pr, verdict, findings) : first;
    }

    /// <summary>The second reviewer of a held design question: the sweep starts it once the first review has ended, and it gives <paramref name="verdict"/>.</summary>
    private protected async Task<PrReviewRow> SecondRead(string pr, string verdict, params string[] findings)
    {
        await _reviews.SweepAsync(Ct);
        var row = _reviews.Of(PrRef.Parse(pr).ShouldNotBeNull()).ShouldNotBeNull();
        row.DesignReads.ShouldBe(2);
        row.State.ShouldBe(PrReviewState.Reviewing);
        return await GiveVerdict(row, pr, verdict, findings);
    }

    /// <summary>Reviews <paramref name="pr"/> once: the first read, however many reads the question later gets.</summary>
    private protected async Task<PrReviewRow> FirstRead(string pr, string verdict, params string[] findings)
    {
        (await Run(Verbs.ReviewPr, pr, "controller")).Error.ShouldBeNull();
        var row = _reviews.Of(PrRef.Parse(pr).ShouldNotBeNull()).ShouldNotBeNull();
        return await GiveVerdict(row, pr, verdict, findings);
    }

    private protected async Task<PrReviewRow> GiveVerdict(PrReviewRow row, string pr, string verdict, string[] findings, string? table = null)
    {
        (await Run(Verbs.PrVerdict, pr, row.Reviewer, [verdict, (table ?? AnswersOf(row)) + "Two things are wrong.", .. findings])).Error.ShouldBeNull();
        // A review the node posted ends after the reviewer's grace, not with the verdict's answer: wait it out.
        for (var i = 0; i < 500 && _reviews.Of(PrRef.Parse(pr).ShouldNotBeNull()) is { PostedId: not null, State: not PrReviewState.Closed }; i++)
        {
            await Task.Delay(10, Ct);
        }
        return _reviews.Of(PrRef.Parse(pr).ShouldNotBeNull()).ShouldNotBeNull();
    }

    private protected WorkerStart[] Fixers => [.. _workers.Started.Where(s => s.Name.Contains("-fix-"))];

    private protected static readonly PrRef Seven = new("acme", "widget", 7);

    /// <summary>The fixer pushes a commit to the PR: its head on GitHub moves; returns the new head.</summary>
    /// <param name="file">The file the fix changes: README.md, which every test finding names, as a real fix does; another one for a push that touches none of them.</param>
    private protected string FixerPushes(string what, string file = "README.md")
    {
        var head = PushToPr(what, file);
        // The fixer pushed from its own worktree, so its HEAD is the new head (a head it lacks is the moved-head stop, pilot #1341).
        if (Directory.Exists(FixWorktree))
        {
            PrOrigins.Git(FixWorktree, "fetch", "-q", "origin", "refs/pull/7/head");
            PrOrigins.Git(FixWorktree, "merge", "-q", "--ff-only", head);
        }
        return head;
    }

    /// <summary>Someone other than the fixer pushes to the PR: its head on GitHub moves, and the fixer's worktree does not have it.</summary>
    private protected string SomeoneElsePushes(string what) => PushToPr(what, null);

    private string PushToPr(string what, string? file)
    {
        var head = PrOrigins.Push(Path.Combine(_root, "work-widget"), 7, what, file);
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Head = head };
        return head;
    }

    private protected string FixWorktree => Path.Combine(WidgetClone, ".claude", "worktrees", "fix-widget-7");

    /// <summary>
    /// <c>git status</c> fails in <paramref name="folder"/> (an index git cannot read), every other git call runs as usual: the node's own decision on a
    /// folder it could not read, not git's. Returns every git call the node made from then on, for a test that no <c>worktree remove</c> ran.
    /// </summary>
    private protected System.Collections.Concurrent.ConcurrentQueue<string> StatusFailsIn(string folder)
    {
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var full = Path.GetFullPath(folder).TrimEnd('\\', '/');
        _testGit.Intercept = (args, cwd) =>
        {
            ran.Enqueue(string.Join(' ', args));
            return args is ["status", ..] && string.Equals(Path.GetFullPath(cwd).TrimEnd('\\', '/'), full, StringComparison.OrdinalIgnoreCase)
                ? new GitRun(128, "", "fatal: unable to read index")
                : null;
        };
        return ran;
    }

    private protected PrReviewRow Row => _reviews.Of(Seven).ShouldNotBeNull();

    /// <summary>The rounds of a PR whose loop is held at the runaway guard (#1371): eight rounds with changes, no answers stored.</summary>
    internal static ReviewRound[] RunawayHeld(string lastFindings = "") =>
        [.. Enumerable.Range(1, ReviewConvergence.RunawayRounds).Select(n => new ReviewRound
        {
            Round = n, Verdict = ReviewState.Changes, Findings = n == ReviewConvergence.RunawayRounds ? lastFindings : ""
        })];

    /// <summary>The rounds a PR already has, behind enough earlier rounds with changes to hold its loop at the runaway guard (their points are not carried).</summary>
    internal static ReviewRound[] RunawayHeldOver(ReviewRound[]? rounds) =>
        RunawayHeldBehind(rounds ?? []);

    private static ReviewRound[] RunawayHeldBehind(ReviewRound[] existing) =>
        [.. RunawayHeld().Take(Math.Max(0, ReviewConvergence.RunawayRounds - existing.Count(r => r.Verdict == ReviewState.Changes))).Select((r, i) => r with { Round = i - 100 }), .. existing];

    private protected const string EarlierPoints = "## Earlier points\n| Point | Answer | Where or reason |\n|---|---|---|\n";

    /// <summary>
    /// Drives the PR to a held fix loop by its answers (pilot #1936): three fixers each push, and the fourth review answers R2.1 not addressed
    /// after the third review called it addressed, so the settled point came back (Regressed). Returns the ring. R1.1 is addressed, R3.1 left with a reason.
    /// </summary>
    private protected async Task<CardRow> RegressedAsync()
    {
        await Review("acme/widget#7", "changes", "README.md:1 first problem");
        await Round(FixerPushes("one"), "changes", "README.md:1 second problem");
        await Round(FixerPushes("two"), "changes", "README.md:1 third problem");
        Fixers.Length.ShouldBe(3);
        var head = FixerPushes("three");
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        var answers = EarlierPoints + "| R1.1 | addressed | README.md:1 |\n| R2.1 | not addressed | |\n| R3.1 | deferred: owner decision | the owner decides the wording |\n\n";
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "changes", answers + "Round report.", "README.md:1 fourth problem")).Error.ShouldBeNull();
        return _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixCappedKind).ShouldHaveSingleItem();
    }

    /// <summary>A review at <paramref name="head"/> that answers R1.1, addressed by the review before, not addressed: the fix undid itself (Regressed).</summary>
    private protected async Task RegressedRoundAsync(string head, string finding)
    {
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        var earlier = ReviewPoints.ToAnswer(Row.Rounds ?? [], Row.DesignReads == 2);
        var table = EarlierPoints + string.Join("\n", earlier.Select(p => $"| {p.Id} | {(p.Id == "R1.1" ? "not addressed" : "addressed")} | README.md:1 |")) + "\n\n";
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "changes", table + "Round report.", finding)).Error.ShouldBeNull();
    }

    /// <summary>The next review of a held-then-allowed PR: R1.1, addressed before, is not addressed now, so the same reason (Regressed) holds again.</summary>
    private protected Task RegressAgainAsync(string finding) => RegressedRoundAsync(Row.Head, finding);

    /// <summary>One fresh review at <paramref name="head"/> after a fixer's push, its reviewer giving <paramref name="verdict"/>.</summary>
    private protected async Task Round(string head, string verdict, params string[] findings)
    {
        await _reviews.SweepAsync(Ct);
        Row.Head.ShouldBe(head);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, [verdict, AnswersOf(Row) + "Round report.", .. findings])).Error.ShouldBeNull();
    }

    private protected static SessionRow Session(string name, SessionState state, string id = "abcd1234") => new()
    {
        Id = id, SessionId = id + "-0000", Name = name, Kind = SessionKind.Background, Cwd = "/x", Role = SessionRole.Worker,
        ContextTokens = 0, ContextWindow = 1, State = state, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>The fixer's own session row: its name and the job it was started as, which is how the node knows it (pilot #1247).</summary>
    private protected SessionRow FixerSession(SessionState state) => Session(Row.Fixer.ShouldNotBeNull(), state, Row.FixerJob.ShouldNotBeNull());
}

/// <summary>Part 1 of PrFixTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class PrFixTests1 : PrFixTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AChangesVerdictOnAnOwnPrInATrackedRepoStartsOneFixerOnThePrsBranch()
    {
        var row = await Review("acme/widget#7", "changes", "README.md:1 hello is not a greeting", "README.md:1 and no test");

        var start = Fixers.ShouldHaveSingleItem();
        var worktree = Path.Combine(WidgetClone, ".claude", "worktrees", "fix-widget-7");
        (start.Name, start.RepoPath, start.Plane).ShouldBe(("du1-fix-widget-7", WidgetClone, "fix-widget-7"));
        (row.Fixer, row.FixWorktree, row.FixRound, row.FixerJob).ShouldBe(("du1-fix-widget-7", worktree, 1, "job00002"));
        PrOrigins.Git(worktree, "symbolic-ref", "--short", "HEAD").ShouldBe("feature/seven");
        start.Brief.ShouldContain("README.md:1 hello is not a greeting");
        start.Brief.ShouldContain("Two things are wrong.");
        start.Brief.ShouldContain("the node follows up a merged PR's commits");
        start.Brief.ShouldContain("never rebase");
        start.Brief.ShouldContain("never with force");
        start.Brief.ShouldContain("gh pr comment 7 -R acme/widget");
        start.Brief.ShouldContain("End your turn once the push");
        _state.Cards().ShouldContain(c => c.Kind == PrReviews.FixStartedKind && c.Bin == CardBin.Handled);

        // The review ends with its post, and takes neither the fixer nor its worktree.
        row.State.ShouldBe(PrReviewState.Closed);
        await _reviews.SweepAsync(Ct);
        var after = _reviews.Of(new PrRef("acme", "widget", 7)).ShouldNotBeNull();
        (after.State, after.Fixer, after.FixerJob).ShouldBe((PrReviewState.Closed, "du1-fix-widget-7", "job00002"));
        Directory.Exists(worktree).ShouldBeTrue();
        _workers.Stopped.ShouldNotContain("job00002");

        // Another verdict, or a sweep, starts no second.
        (await Run(Verbs.PrVerdict, "acme/widget#7", after.Reviewer, "changes", "Again.")).Error.ShouldNotBeNull();
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("fixing it already");
        await _reviews.SweepAsync(Ct);
        Fixers.Length.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFreshReviewKeepsTheFixerAndItsRepeatedChangesVerdictStartsNoSecond()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Review("acme/widget#7", "changes", "README.md:1 still wrong");

        Fixers.ShouldHaveSingleItem();
        _reviews.Of(new PrRef("acme", "widget", 7)).ShouldNotBeNull().Fixer.ShouldBe("du1-fix-widget-7");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnApproveOnAnOwnPrStartsNoFixer()
    {
        await Review("acme/widget#7", "approve");

        Fixers.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrByAnotherLoginRaisesAForYouCardWhoseFixItStartsTheSameFixer()
    {
        _github.Login = "controller";
        await Review("acme/widget#7", "changes", "README.md:1 wrong");

        Fixers.ShouldBeEmpty();
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixOfferKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        var choice = card.Choices.ShouldHaveSingleItem();
        (choice.Label, choice.Verb, choice.Target).ShouldBe(("Fix it", Verbs.FixPr, "pr/acme/widget#7"));

        (await Run(choice.Verb, "acme/widget#7", "controller")).Error.ShouldBeNull();

        var start = Fixers.ShouldHaveSingleItem();
        (start.Name, start.RepoPath).ShouldBe(("du1-fix-widget-7", WidgetClone));
        _reviews.Of(new PrRef("acme", "widget", 7)).ShouldNotBeNull().FixRound.ShouldBe(1);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixOfferKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheWatchtowersFixerKeepsTheGuardsTheNodesOwnFixerKeeps()
    {
        // The review of #470: review fix from the watchtower must not start what the node's own fixer would not.
        Task<CommandResult> WatchtowersFix(string pr) =>
            _reviews.RunAsync(new CommandRequest { Verb = Verbs.FixPr, Target = $"pr/{pr}", Args = [], Who = "du1-watchtower", Autopilot = true }, Ct);

        // Another author's PR, Fix it not chosen: refused, and the person's card stays.
        _github.Login = "controller";
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        (await WatchtowersFix("acme/widget#7")).Error.ShouldNotBeNull().ShouldContain("Fix it has not been chosen");
        Fixers.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == PrReviews.FixOfferKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ADesignQuestionRingsAndStartsNoFixer()
    {
        await Review("acme/widget#7", "changes", "README.md:1 design: should this be a service at all?");

        Fixers.ShouldBeEmpty();
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("should this be a service at all?");
        _reviews.Of(new PrRef("acme", "widget", 7)).ShouldNotBeNull().Fixer.ShouldBeNull();
    }
}

/// <summary>Part 2 of PrFixTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class PrFixTests2 : PrFixTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnUntrackedRepoGetsNoFixerAndRingsTheOwnerWithTheFindings()
    {
        await Review("acme/gadget#9", "changes", "README.md:1 wrong");

        Fixers.ShouldBeEmpty();
        // It used to leave only the posted Handled line (pilot #527); now one open Ring card carries the findings.
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixOfferKind || c.Kind == PrReviews.DesignKind || c.Kind == PrReviews.FixFailedKind);
        var ring = _state.Cards(openOnly: true).Single(c => c.Kind == PrReviews.NoFixerKind);
        ring.Bin.ShouldBe(CardBin.Ring);
        ring.Detail.ShouldNotBeNull().ShouldContain("README.md:1 wrong");
        (await Run(Verbs.FixPr, "acme/gadget#9", "controller")).Error.ShouldNotBeNull().ShouldContain("not a repo the node tracks");
    }

    [Fact]
    public async Task APrAFlightOwnsStartsNoFixer()
    {
        _state.PutFlight(new FlightRow
        {
            Code = "WID1", Repo = "widget", RepoPath = WidgetClone, Issue = 1, Branch = "feature/seven", Worktree = Path.Combine(_root, "plane-WID1"),
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 7, PullRequestUrl = "https://github.com/acme/widget/pull/7",
        });

        // A flight's PR has one review, the flight's (PIL483): review-pr on it is refused, so no reviewer and no fixer start.
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("mcp__pilot__flight_review WID1");
        _reviews.Of(new PrRef("acme", "widget", 7)).ShouldBeNull();

        Fixers.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixOfferKind || c.Kind == PrReviews.DesignKind);
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("mcp__pilot__flight_review WID1");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixersPushStopsItRemovesItsWorktreeAndStartsOneFreshReviewCarryingTheRound()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Directory.Exists(FixWorktree).ShouldBeTrue();
        var head = FixerPushes("fixed");

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        _workers.Stopped.ShouldContain("job00002");
        Directory.Exists(FixWorktree).ShouldBeFalse();
        var row = Row;
        (row.State, row.Head, row.Fixer, row.FixWorktree, row.FixRound).ShouldBe((PrReviewState.Reviewing, head, null, null, 1));
        _workers.Started.Count(s => s.Name.Contains("-review-")).ShouldBe(2);
        Fixers.Length.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFreshReviewOfAFixersPushThatPassesWithGreenChecksQueuesThePr()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var head = FixerPushes("fixed");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        _github.Queue = GhAnswers.MergeQueue("idle", head);

        await Round(head, "approve");
        await _reviews.SweepAsync(Ct);

        _github.Merged.ShouldBe([(7, head, "squash")]);
        Row.QueuedAt.ShouldNotBeNull();
        _state.Cards().ShouldContain(c => c.Kind == PrReviews.QueuedKind && c.Bin == CardBin.Handled);
        Fixers.Length.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChangesOnRoundTwoStartsTheNextFixerWithRoundTwoAndStatusSaysSo()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("fixed once"), "changes", "README.md:1 still wrong");

        Fixers.Length.ShouldBe(2);
        Fixers[1].Brief.ShouldContain("README.md:1 still wrong");
        (Row.Fixer, Row.FixRound).ShouldBe(("du1-fix-widget-7", 2));
        _state.PutSession(FixerSession(SessionState.Working));
        var lines = StatusMarkdown.Build(_state.Snapshot()).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        lines[Array.FindIndex(lines, l => l.Contains("acme/widget#7")) + 1].ShouldContain("fixing, du1-fix-widget-7, round 2, working");
    }

    private const string NotBlocking = "Fine.\n\n## Not blocking\n- the title could be shorter in README.md:2\n";

    /// <summary>A passing review of the own PR #7 that leaves a not-blocking note, checks green and the queue idle: the points a fixer is to make.</summary>
    private async Task<string> ApprovedWithAPointLeft()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/widget#7"].Head);
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "approve", NotBlocking)).Error.ShouldBeNull();
        return Row.Head;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnApproveThatLeavesAPointOnAnOwnPrStartsOneFixerHoldsTheMergeAndMergesAfterItsPushIsReviewed()
    {
        var first = await ApprovedWithAPointLeft();

        await _reviews.SweepAsync(Ct);

        var start = Fixers.ShouldHaveSingleItem();
        start.Brief.ShouldContain("the title could be shorter");
        start.Brief.ShouldContain("Make them; they are your work here");
        Row.FixRound.ShouldBe(1);
        _github.Merged.ShouldBeEmpty("the merge waits for the fixer's push to be reviewed");
        _github.IssuesCreated.ShouldBeEmpty();

        // While it works, a sweep starts no second fixer and merges nothing.
        await _reviews.SweepAsync(Ct);
        Fixers.Length.ShouldBe(1);
        _github.Merged.ShouldBeEmpty();

        // The person's Merge on the card keeps the hold too, and says what is happening.
        (await Run(Verbs.Merge, "acme/widget#7", "controller", first)).Error.ShouldNotBeNull().ShouldContain("not merged yet");
        _github.Merged.ShouldBeEmpty();

        var head = FixerPushes("made the note");
        _github.Queue = GhAnswers.MergeQueue("idle", head);
        await Round(head, "approve");
        await _reviews.SweepAsync(Ct);

        Fixers.Length.ShouldBe(1);
        _github.Merged.ShouldBe([(7, head, "squash")]);
        _github.IssuesCreated.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixerStartedOnAPassingReviewsPointsThatEndsWithoutAPushRingsOnceAndFixItStartsTheNextAndClosesTheCard()
    {
        await ApprovedWithAPointLeft();
        await _reviews.SweepAsync(Ct);
        Fixers.ShouldHaveSingleItem();

        _state.PutSession(FixerSession(SessionState.Ended));
        await _reviews.SweepAsync(Ct);

        await _reviews.SweepAsync(Ct);

        // The points are still unmade, but the node starts one fixer per head (pilot #2021): the card stands until the person presses Fix it.
        Fixers.Length.ShouldBe(1);
        _state.Cards(openOnly: true).Count(c => c.Kind == PrReviews.FixEndedKind).ShouldBe(1);
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(2);
        Row.FixRound.ShouldBe(2);
        _state.Cards().Count(c => c.Kind == PrReviews.FixEndedKind).ShouldBe(1, "the no-push end rang once");
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);
        _github.Merged.ShouldBeEmpty();

        // The first fixer's ended session is still listed under the same name, and the second's is not listed yet: the second is not taken for ended,
        // and no third is started (tianwen#2435 had three fixers for one answer; pilot #1247).
        await _reviews.SweepAsync(Ct);
        Fixers.Length.ShouldBe(2);
        Row.Fixer.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheFixItChoiceOnAPassingReviewsPointsStartsAFixerInsteadOfBeingRefused()
    {
        // The node's own start on the points fails (the verdict's sweep, waited for), so the card is up and no fixer runs when the person presses it.
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/widget#7"].Head);
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        _workers.Fail = new FlightException("claude --bg did not start");
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "approve", NotBlocking)).Error.ShouldBeNull();
        _workers.Fail = null;
        Fixers.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == PrReviews.FixFailedKind);

        // The card of a failed start presses this verb: the review passed, but it left points to make, so the press starts a fixer and is not refused for
        // having nothing to fix. The node's own start failed first (the verdict's sweep, waited for), which is what puts the card up.
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        Fixers.ShouldHaveSingleItem().Brief.ShouldContain("the title could be shorter");
        Row.FixRound.ShouldBe(1);
        // A press while that fixer works is refused for it, never a second fixer (#1247).
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("fixing it already");
        Fixers.Length.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheFixItChoiceOnAPassingReviewWithNothingLeftIsStillRefused()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 1, 1);
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/widget#7"].Head);
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.PrVerdict, "acme/widget#7", Row.Reviewer, "approve", "Fine.")).Error.ShouldBeNull();

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("nothing to fix");
    }

}

/// <summary>Part 3 of PrFixTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class PrFixTests3 : PrFixTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AHeldFixLoopRingsTheReasonAndStartsNoFourthFixer()
    {
        var ring = await RegressedAsync();

        Fixers.Length.ShouldBe(3);
        Row.Fixer.ShouldBeNull();
        ring.Bin.ShouldBe(CardBin.Ring);
        ring.Title.ShouldContain("acme/widget#7");
        ring.Title.ShouldContain("4 rounds");
        ring.Title.ShouldContain("point R2.1 came back");
        ring.Detail.ShouldNotBeNull().ShouldContain("fourth problem");
        ring.Link.ShouldNotBeNull().ShouldContain("/pull/7");
        // Nor does the watchtower start a fourth (the review of #470): that is the person's.
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.FixPr, Target = "pr/acme/widget#7", Args = [], Who = "du1-watchtower", Autopilot = true }, Ct))
            .Error.ShouldNotBeNull().ShouldContain("fix loop is held");
        Fixers.Length.ShouldBe(3);
    }

    /// <summary>
    /// A fixer that ended with a commit it did not push, and a file it did not commit, keeps its worktree and the work in it: the card names both and
    /// where they are (pilot #1247: tianwen#2435's fix sat in a commit on a detached HEAD, and the worktree it was in was force-removed).
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixerThatEndsWithWorkLeftKeepsItsWorktreeAndTheCardNamesTheWork()
    {
        RealGit();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var worktree = Row.FixWorktree.ShouldNotBeNull();
        var git = new GitCli();
        File.WriteAllText(Path.Combine(worktree, "fixed.txt"), "the fix\n");
        (await git.RunAsync(["add", "fixed.txt"], worktree, Ct)).Ok.ShouldBeTrue();
        (await git.RunAsync(["-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "make the README right"], worktree, Ct)).Ok.ShouldBeTrue();
        File.WriteAllText(Path.Combine(worktree, "half.txt"), "not committed\n");
        _state.PutSession(FixerSession(SessionState.Ended));

        await _reviews.SweepAsync(Ct);

        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain($"the fixer left work in {worktree}, kept there");
        card.Detail.ShouldContain("1 commit not pushed");
        card.Detail.ShouldContain("make the README right");
        card.Detail.ShouldContain("1 file not committed (half.txt)");
        Directory.Exists(worktree).ShouldBeTrue("the work is kept, not force-removed");
        File.Exists(Path.Combine(worktree, "half.txt")).ShouldBeTrue();
        Row.Fixer.ShouldBeNull("the fixer is done with; its worktree stays for the person");
    }

    /// <summary>
    /// A fixer whose turn ended on a pilot run job of its own is waiting, not finished (pilot #1309: tianwen #2474 and #2476): no card, no stop, the row
    /// keeps its Fixer; once the job has ended the usual no-push end runs.
    /// </summary>
    [Theory]
    [InlineData(JobState.Running, true)]
    [InlineData(JobState.Queued, true)]
    [InlineData(JobState.Running, false)]
    [InlineData(JobState.Queued, false)]
    public async Task AFixerThatEndedItsTurnOnAnOpenJobOfItsOwnIsWaitingNotEnded(JobState open, bool byId)
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var fixer = Row.Fixer.ShouldNotBeNull();
        _state.PutSession(FixerSession(SessionState.Ended));
        var job = new JobRow
        {
            Id = "j4009", Command = "dotnet build", Cwd = _root, State = open, LogPath = Path.Combine(_root, "j4009.log"), Timeout = TimeSpan.FromMinutes(30), StartedAt = new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero),
            Owner = byId ? Row.FixerJob : "an-earlier-id", OwnerName = byId ? null : fixer,
        };
        _state.PutJob(job);

        await _reviews.SweepAsync(Ct);

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);
        Row.Fixer.ShouldBe(fixer);
        Row.FixerJob.ShouldNotBeNull();

        _state.PutJob(job with { State = JobState.Succeeded });
        await _reviews.SweepAsync(Ct);

        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        Row.Fixer.ShouldBeNull();
    }

    /// <summary>
    /// A fixer whose own job has ended but whose outcome the node has not told it yet (EndedAt set, ToldAt null) reads Ended, and is still
    /// waiting: no resume, no card. Once the grace from the job's end has passed with no turn of its own, the resume runs (pilot #1309 go-around).
    /// </summary>
    [Fact]
    public async Task AFixerWhoseJobEndedButWasNotToldYetIsStillWaitingAndItsResumeIsNotSpent()
    {
        var said = new List<string>();
        _reviews.ResumeFixer = (id, _, _) => { said.Add(id); return Task.FromResult<string?>(null); };
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var fixer = Row.Fixer.ShouldNotBeNull();
        var session = FixerSession(SessionState.Ended) with { LastResponseAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
        _state.PutSession(session);
        var job = new JobRow
        {
            Id = "j4010", Command = "dotnet build", Cwd = _root, State = JobState.Succeeded, LogPath = Path.Combine(_root, "j4010.log"), Timeout = TimeSpan.FromMinutes(30),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2), EndedAt = DateTimeOffset.UtcNow, ToldAt = null, Owner = Row.FixerJob,
        };
        _state.PutJob(job);

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty("the job's end has not reached the fixer yet");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);
        Row.Fixer.ShouldBe(fixer);
        Row.FixerResumedJob.ShouldBeNull();

        // Past the grace with no turn since the job's end, the end is its own: the one resume runs.
        _state.PutSession(session with { LastResponseAt = DateTimeOffset.UtcNow.AddMinutes(-15) });
        _state.PutJob(job with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-20), EndedAt = DateTimeOffset.UtcNow.AddMinutes(-10) });
        await _reviews.SweepAsync(Ct);

        said.ShouldHaveSingleItem();
        Row.FixerResumedJob.ShouldNotBeNull();
    }

    /// <summary>A fixer that ended its turn with the head unmoved is resumed once, through the resume hook, before any card (pilot #1309).</summary>
    [Fact]
    public async Task AnEndedFixerWithTheHeadUnmovedIsResumedOnceAndASecondEndRingsWithTheWorkLine()
    {
        var said = new List<(string Id, string Text)>();
        _reviews.ResumeFixer = (id, text, _) => { said.Add((id, text)); return Task.FromResult<string?>(null); };
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var job = Row.FixerJob.ShouldNotBeNull();
        _state.PutSession(FixerSession(SessionState.Ended));

        await _reviews.SweepAsync(Ct);

        var one = said.ShouldHaveSingleItem();
        one.Id.ShouldBe(job);
        one.Text.ShouldContain("nothing pushed");
        one.Text.ShouldContain("Commit and push it to the PR's branch");
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);
        (Row.Fixer, Row.FixerResumedJob).ShouldBe((Row.Fixer.ShouldNotBeNull(), job));

        await _reviews.SweepAsync(Ct);

        said.Count.ShouldBe(1, "once per fixer job");
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("head is still");
        Row.Fixer.ShouldBeNull();
        Row.FixerResumedJob.ShouldBeNull();
    }

    [Fact]
    public async Task AResumeThatCouldNotBeDeliveredRaisesTheCardAtOnce()
    {
        _reviews.ResumeFixer = (_, _, _) => Task.FromResult<string?>("session is wound down");
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _state.PutSession(FixerSession(SessionState.Ended));

        await _reviews.SweepAsync(Ct);

        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        Row.Fixer.ShouldBeNull();
    }

    /// <summary>A fixer a person stopped reads Ended too; waking it would undo the stop, so the card is raised at once (pilot #1309 go-around).</summary>
    [Fact]
    public async Task AFixerTheLedgerRecordsAsStoppedByAPersonIsNotResumedAndTheCardIsRaisedAtOnce()
    {
        var said = new List<string>();
        _reviews.ResumeFixer = (id, _, _) => { said.Add(id); return Task.FromResult<string?>(null); };
        var ledger = new Pilot.Node.Sessions.SessionLedger();
        _reviews.Ledger = ledger;
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var session = FixerSession(SessionState.Ended);
        _state.PutSession(session);
        ledger.Adopt(session);
        ledger.Stopped([session.Id], $"{SessionEndReasons.Person}: not this one", "person");

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty("a stopped fixer is not woken");
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        Row.Fixer.ShouldBeNull();
    }

    /// <summary>A fixer that ended on its own (ledger reason Finished) is resumed.</summary>
    [Fact]
    public async Task AFixerTheLedgerRecordsAsFinishedIsResumed()
    {
        var said = new List<string>();
        _reviews.ResumeFixer = (id, _, _) => { said.Add(id); return Task.FromResult<string?>(null); };
        var ledger = new Pilot.Node.Sessions.SessionLedger();
        _reviews.Ledger = ledger;
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var session = FixerSession(SessionState.Ended);
        _state.PutSession(session);
        ledger.Adopt(session);
        ledger.Stopped([session.Id], SessionEndReasons.Finished, "claude");

        await _reviews.SweepAsync(Ct);

        said.ShouldHaveSingleItem();
    }

    /// <summary>The second end's card names the work the fixer left in its worktree (uncommitted files and unpushed commits), after the one resume.</summary>
    [Fact]
    // Slow: it commits in the fix worktree and reads what is left with real git (RealGit()), a real process.
    [Trait("Category", "Slow")]
    public async Task ASecondEndWithWorkLeftRingsWithTheWorkNamed()
    {
        RealGit();
        _reviews.ResumeFixer = (_, _, _) => Task.FromResult<string?>(null);
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var worktree = Row.FixWorktree.ShouldNotBeNull();
        var git = new GitCli();
        File.WriteAllText(Path.Combine(worktree, "fixed.txt"), "the fix\n");
        (await git.RunAsync(["add", "fixed.txt"], worktree, Ct)).Ok.ShouldBeTrue();
        (await git.RunAsync(["-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "make the README right"], worktree, Ct)).Ok.ShouldBeTrue();
        File.WriteAllText(Path.Combine(worktree, "half.txt"), "not committed\n");
        _state.PutSession(FixerSession(SessionState.Ended));

        await _reviews.SweepAsync(Ct);
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);
        await _reviews.SweepAsync(Ct);

        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain($"the fixer left work in {worktree}, kept there");
        card.Detail.ShouldContain("1 commit not pushed");
        card.Detail.ShouldContain("1 file not committed (half.txt)");
    }

    [Fact]
    public async Task AFixerThatPushedAfterTheResumeTakesTheHeadMovedPath()
    {
        _reviews.ResumeFixer = (_, _, _) => Task.FromResult<string?>(null);
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _state.PutSession(FixerSession(SessionState.Ended));
        await _reviews.SweepAsync(Ct);
        Row.FixerResumedJob.ShouldNotBeNull();

        FixerPushes("the fix");
        await _reviews.SweepAsync(Ct);

        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);
        Row.Fixer.ShouldBeNull();
        Row.FixerResumedJob.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixerThatEndsWithoutPushingLeavesACardWithFixItAndNoReview()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _state.PutSession(FixerSession(SessionState.Ended));

        await _reviews.SweepAsync(Ct);

        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        (card.Bin, card.Choices.ShouldHaveSingleItem().Label).ShouldBe((CardBin.ForYou, "Fix it"));
        Directory.Exists(FixWorktree).ShouldBeFalse();
        Row.State.ShouldBe(PrReviewState.Closed);
        Row.Fixer.ShouldBeNull();
        _workers.Started.Count(s => s.Name.Contains("-review-")).ShouldBe(1);

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Row.FixRound.ShouldBe(2);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrMergedMeanwhileEndsItsFixerAndWorktree()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };

        await _reviews.SweepAsync(Ct);

        _workers.Stopped.ShouldContain("job00002");
        Directory.Exists(FixWorktree).ShouldBeFalse();
        Row.Fixer.ShouldBeNull();
        _workers.Started.Count(s => s.Name.Contains("-review-")).ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewStartedByHandKeepsTheRoundCount()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await Round(FixerPushes("one"), "changes", "README.md:1 wrong again");
        Row.FixRound.ShouldBe(2);

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        Row.FixRound.ShouldBe(2);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task StatusListsTheFixUnderTheReviewLineEvenOnceTheReviewClosed()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await _reviews.SweepAsync(Ct);
        _reviews.Of(new PrRef("acme", "widget", 7)).ShouldNotBeNull().State.ShouldBe(PrReviewState.Closed);

        _state.PutSession(FixerSession(SessionState.Working));
        var lines = StatusMarkdown.Build(_state.Snapshot()).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var at = Array.FindIndex(lines, l => l.Contains("acme/widget#7"));
        at.ShouldBeGreaterThanOrEqualTo(0);
        lines[at + 1].ShouldContain("fixing, du1-fix-widget-7, round 1, working");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixPrOnAPrWithNoReviewHereStartsAReviewFirstAndAFixPrOnAPassedReviewIsStillRefused()
    {
        var log = new StringWriter();
        _reviews.Error = log;
        _reviews.Of(Seven).ShouldBeNull();

        var made = await Run(Verbs.FixPr, "acme/widget#7", "controller");

        made.Error.ShouldBeNull();
        var row = Row;
        (row.State, row.Fixer).ShouldBe((PrReviewState.Reviewing, null));
        _workers.Started.Count(s => s.Name.Contains("-review-")).ShouldBe(1);
        Fixers.ShouldBeEmpty();
        log.ToString().ShouldContain($"fix-pr pr/acme/widget#7, asked by controller: no review of acme/widget#7 here, so a review was started first (started {row.Reviewer} at {row.Head[..9]})");

        // Its verdict then goes the usual way: an approve leaves nothing to fix, and a fix-pr on it is refused.
        (await Run(Verbs.PrVerdict, "acme/widget#7", row.Reviewer, "approve", "Fine.")).Error.ShouldBeNull();
        Fixers.ShouldBeEmpty();
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("did not ask for changes");
        _workers.Started.Count(s => s.Name.Contains("-review-")).ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixPrOnAPrWithNoReviewHereFixesItsFindingsWhenTheNewReviewAsksForChanges()
    {
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        var reviewer = Row.Reviewer;

        (await Run(Verbs.PrVerdict, "acme/widget#7", reviewer, "changes", "Wrong.", "README.md:1 wrong")).Error.ShouldBeNull();

        Fixers.ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixPrWritesOneLineToTheLogStartedWhenItStartsAFixerAndRefusedWhenItDoesNot()
    {
        var log = new StringWriter();
        _reviews.Error = log;
        _github.Login = "controller";
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        log.GetStringBuilder().Clear();

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull();

        var lines = log.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2);
        lines[0].ShouldBe($"fix-pr pr/acme/widget#7, asked by controller: started du1-fix-widget-7 at {Row.Head[..9]}");
        lines[1].ShouldStartWith("fix-pr pr/acme/widget#7, asked by controller: refused: ");
        lines[1].ShouldContain("fixing it already");
    }
}

/// <summary>
/// The rule behind the node's press of "Review the fixer's push" (<see cref="PrReviews.WhyNoReviewAsync"/>, pilot #1311), run against the fake GitHub
/// rather than a canned answer: it presses only on an open PR whose head, as GitHub reads it now, has no review standing or running.
/// </summary>
public sealed class PrReviewRuleTests : PrFixTestsBase
{
    private const string Repo = "acme/widget";

    private void Put(PrReviewState state, string head) => _state.PutPrReview(new PrReviewRow
    {
        Repo = Repo, Number = 7, Url = "https://github.com/acme/widget/pull/7", Base = "main", Head = head, ClonePath = WidgetClone,
        Worktree = WidgetClone, Reviewer = "du1-review-widget-7", Author = "ada", State = state, StartedAt = DateTimeOffset.UtcNow,
    });

    private string Head => _github.Prs["acme/widget#7"].Head;

    private void SetPr(Func<PullRequest, PullRequest> change) => _github.Prs["acme/widget#7"] = change(_github.Prs["acme/widget#7"]);

    [Fact]
    public async Task AMergedOrClosedPrHasNoReviewStarted()
    {
        SetPr(p => p with { State = "MERGED" });
        (await _reviews.WhyNoReviewAsync(Seven, Ct)).ShouldNotBeNull().ShouldContain("merged");
        SetPr(p => p with { State = "CLOSED" });
        (await _reviews.WhyNoReviewAsync(Seven, Ct)).ShouldNotBeNull().ShouldContain("closed");
    }

    [Fact]
    public async Task AnEmptyHeadHasNoReviewStarted()
    {
        SetPr(p => p with { Head = "" });
        (await _reviews.WhyNoReviewAsync(Seven, Ct)).ShouldNotBeNull().ShouldContain("head");
    }

    [Fact]
    public async Task AReviewRunningAtTheCurrentHeadBlocksAnother()
    {
        Put(PrReviewState.Reviewing, Head);
        (await _reviews.WhyNoReviewAsync(Seven, Ct)).ShouldNotBeNull().ShouldContain("runs");
    }

    [Fact]
    public async Task AReviewStandingAtTheCurrentHeadBlocksAnother()
    {
        Put(PrReviewState.Reviewed, Head);
        (await _reviews.WhyNoReviewAsync(Seven, Ct)).ShouldNotBeNull().ShouldContain("stands");
    }

    [Fact]
    public async Task AReviewOfAnOlderHeadLeavesTheNewOneToReview()
    {
        Put(PrReviewState.Reviewed, "0000000000000000000000000000000000000001");
        (await _reviews.WhyNoReviewAsync(Seven, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task NoReviewRowLeavesTheOpenPrToReview()
    {
        (await _reviews.WhyNoReviewAsync(Seven, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task AClosedReviewRowAtTheSameHeadLeavesItToReview()
    {
        Put(PrReviewState.Closed, Head);
        (await _reviews.WhyNoReviewAsync(Seven, Ct)).ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixerIsNotStartedWhileGitHubsHeadIsNotTheOneTheReviewRead()
    {
        await Review("acme/widget#7", "comment", "README.md:1 design: should this be a service at all?");
        FixerPushes("someone rebuilt the branch");

        var refused = await Run(Verbs.FixPr, "acme/widget#7", "controller", "Keep", "it", "a", "library");

        refused.Error.ShouldNotBeNull().ShouldContain("a review of the new head comes first");
        Fixers.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFixerIsNotStartedWhileAFixerSessionOfThePrLivesEvenIfTheRowNamesNone()
    {
        await Review("acme/widget#7", "comment", "README.md:1 design: should this be a service at all?");
        _state.PutSession(Session("du1-fix-widget-7x", SessionState.Working, "job00077") with { Role = SessionRole.Fixer, Pr = 7, Repo = "widget" });

        var refused = await Run(Verbs.FixPr, "acme/widget#7", "controller", "Keep", "it", "a", "library");

        refused.Error.ShouldNotBeNull().ShouldContain("fixing it already");
        Fixers.ShouldBeEmpty();
    }
}
